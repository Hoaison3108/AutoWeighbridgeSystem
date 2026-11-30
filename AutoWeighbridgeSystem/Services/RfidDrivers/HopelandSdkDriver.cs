using System;
using System.Linq;
using System.Threading;
using RFIDReaderAPI;
using RFIDReaderAPI.Interface;
using RFIDReaderAPI.Models;
using Serilog;

namespace AutoWeighbridgeSystem.Services.RfidDrivers
{
    /// <summary>
    /// Driver cho đầu đọc UHF RFID Hopeland kết nối qua Serial Port (COM).
    /// <para>
    /// SDK Hopeland sử dụng pattern callback: sau khi <see cref="RFIDReader.CreateSerialConn"/>
    /// thành công, SDK tự động gọi <see cref="OutPutTags"/> trên background thread
    /// mỗi khi phát hiện thẻ EPC mới trong vùng đọc.
    /// </para>
    /// <para>
    /// <b>EPC deduplication:</b> SDK gọi callback liên tục với tần suất cao khi
    /// thẻ vẫn còn trong vùng đọc. Driver áp dụng cooldown <see cref="EpcCooldownMs"/>
    /// để chỉ phát <see cref="CardDetected"/> một lần mỗi <c>3000ms</c> cho cùng EPC.
    /// </para>
    /// </summary>
    public sealed class HopelandSdkDriver : IRfidReaderDriver, IAsynchronousMessage, IAsynBarCodeMessage
    {
        // =========================================================================
        // CONFIG
        // =========================================================================

        /// <summary>Thời gian (ms) bỏ qua EPC trùng lặp — ngăn phát event liên tục.</summary>
        private const int EpcCooldownMs = 2000;

        // =========================================================================
        // STATE
        // =========================================================================

        /// <summary>
        /// Connection ID trả về từ SDK sau khi kết nối thành công.
        /// Có dạng "COM4:115200".
        /// </summary>
        private string? _connId;

        private volatile bool _disposed;
        private volatile bool _isReading;
        private volatile bool _isHardwareInventoryActive;
        private CancellationTokenSource? _heartbeatCts;

        /// <summary>Lưu thời điểm lần cuối phát event cho từng EPC.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _epcCooldown = new();

        // =========================================================================
        // IRfidReaderDriver
        // =========================================================================

        /// <inheritdoc/>
        public string DriverName => "HopelandSDK";

        /// <inheritdoc/>
        public event Action<string>? CardDetected;

        /// <inheritdoc/>
        public event Action? Disconnected;

        /// <inheritdoc/>
        /// <remarks>
        /// <paramref name="comPort"/> phải là tên COM đơn giản (ví dụ: "COM7").
        /// <paramref name="readerAddress"/> là địa chỉ đầu đọc trên bus RS485 (cấu hình trong appsettings.json, mặc định: 1).
        /// Driver ưu tiên RS485 (<c>Create485Conn</c>). Nếu thất bại, fallback về RS232 (<c>CreateSerialConn</c>).
        /// </remarks>
        public void Open(string comPort, int baudRate, int readerAddress = 1)
        {
            bool isConnected = false;
            string connParam = "";

            // Thử kết nối RS485 với địa chỉ đầu đọc được cấu hình
            connParam = $"{readerAddress}:{comPort}:{baudRate}";
            Log.Information("[RFID-Hopeland] Thử kết nối RS485 (Địa chỉ: {Addr}, Cổng: {Port}, BaudRate: {Baud})", readerAddress, comPort, baudRate);
            isConnected = RFIDReader.Create485Conn(connParam, this, this);

            if (!isConnected)
            {
                Log.Warning("[RFID-Hopeland] Kết nối RS485 thất bại. Thử fallback về Serial/RS232 chuẩn...");
                connParam = $"{comPort}:{baudRate}";
                isConnected = RFIDReader.CreateSerialConn(connParam, this);
            }

            if (!isConnected)
                throw new InvalidOperationException($"[RFID-Hopeland] Không thể kết nối tới {comPort} tại BaudRate {baudRate}. Kiểm tra kết nối vật lý và cổng COM.");

            if (!RFIDReader.CheckConnect(connParam))
            {
                RFIDReader.CloseConn(connParam);
                throw new InvalidOperationException($"[RFID-Hopeland] Kết nối {connParam} không ổn định sau khi mở.");
            }

            _connId = connParam;
            _isHardwareInventoryActive = false;

            Log.Information("[RFID-Hopeland] Đã kết nối thành công tại {ConnId}. (Trạng thái: Tạm dừng / Đợi lệnh quét)", _connId);

            // Khởi động Watchdog Heartbeat 10 giây/lần để phát hiện treo firmware ngầm
            StartHeartbeat();
        }

        /// <inheritdoc/>
        public void Close()
        {
            SafeClose();
        }

        /// <inheritdoc/>
        public void ResumeReading()
        {
            if (string.IsNullOrEmpty(_connId)) return;

            // [SOFTWARE GATING] Chỉ gọi GetEPC kích hoạt sóng phần cứng 1 lần duy nhất
            if (!_isHardwareInventoryActive)
            {
                // S130L là đầu đọc tích hợp chỉ có 1 ăng-ten vật lý ở cổng số 1
                int result = RFIDReader._Tag6C.GetEPC(_connId, eAntennaNo._1, eReadType.Inventory);
                if (result != 0)
                {
                    Log.Warning("[RFID-Hopeland] GetEPC trả về mã lỗi {Code} — Không thể bật sóng phần cứng.", result);
                    return;
                }

                _isHardwareInventoryActive = true;
                Log.Information("[RFID-Hopeland] Đã kích hoạt sóng phần cứng Inventory tại {ConnId}", _connId);
            }

            _isReading = true;
            Log.Information("[RFID-Hopeland] MỞ CỔNG PHẦN MỀM (ResumeReading - Software Gate Open) tại {ConnId}", _connId);
        }

        /// <inheritdoc/>
        public void PauseReading()
        {
            if (string.IsNullOrEmpty(_connId)) return;

            // [SOFTWARE GATING] Chặn mềm bằng cờ _isReading trong bộ nhớ, tuyệt đối KHÔNG gọi Stop() xuống phần cứng
            // Tránh spam lệnh qua RS485 làm tràn buffer và treo firmware đầu đọc Hopeland
            _isReading = false;
            Log.Information("[RFID-Hopeland] KHÓA CỔNG PHẦN MỀM (PauseReading - Software Gate Closed) tại {ConnId}", _connId);
        }

        // =========================================================================
        // IAsynchronousMessage — SDK callbacks
        // =========================================================================

        /// <summary>
        /// SDK gọi method này trên background thread khi phát hiện thẻ EPC.
        /// </summary>
        public void OutPutTags(Tag_Model tag_Model)
        {
            if (tag_Model != null)
            {
                Log.Information("[RFID-Hopeland] Callback OutPutTags: Result=0x{Result:X2}, EPC='{EPC}', RSSI={RSSI}, isReading={IsReading}",
                    tag_Model.Result, tag_Model.EPC, tag_Model.RSSI, _isReading);
            }

            if (!_isReading) return;

            // Bỏ qua nếu tag lỗi hoặc EPC rỗng
            if (tag_Model == null || tag_Model.Result != 0x00) return;
            if (string.IsNullOrWhiteSpace(tag_Model.EPC)) return;

            string epc = tag_Model.EPC.Replace(" ", "").ToUpperInvariant();
            if (string.IsNullOrEmpty(epc)) return;

            // Chống dội thẻ (Deduplication) ở tầng driver
            DateTime now = DateTime.UtcNow;
            if (_epcCooldown.TryGetValue(epc, out DateTime lastTime))
            {
                if ((now - lastTime).TotalMilliseconds < EpcCooldownMs)
                {
                    return; // Vẫn trong thời gian cooldown cho thẻ này -> Bỏ qua
                }
            }
            _epcCooldown[epc] = now;

            Log.Debug("[RFID-Hopeland] EPC phát hiện: {EPC} | RSSI: {RSSI}", epc, tag_Model.RSSI);
            CardDetected?.Invoke(epc);
        }

        /// <summary>SDK gọi khi kết thúc một cycle đọc (dùng cho chế độ single-read).</summary>
        public void OutPutTagsOver() { /* Không cần xử lý ở chế độ continuous inventory */ }

        /// <summary>SDK gọi khi có sự kiện GPI (không dùng trong hệ thống này).</summary>
        public void GPIControlMsg(GPI_Model gpi_model) { }

        /// <summary>SDK gọi khi quét được mã vạch (không dùng trong hệ thống này).</summary>
        public void OutPutBarCode(string barcode) { }

        /// <summary>SDK gọi để ghi debug message (forward sang Serilog Debug).</summary>
        public void WriteDebugMsg(string msg)
            => Log.Debug("[RFID-Hopeland-SDK] {Msg}", msg);

        /// <summary>SDK gọi để ghi log (forward sang Serilog Information).</summary>
        public void WriteLog(string msg)
            => Log.Information("[RFID-Hopeland-SDK] {Msg}", msg);

        /// <summary>SDK gọi khi port đang kết nối — phát Disconnected nếu mất kết nối giữa chừng.</summary>
        public void PortConnecting(string connId)
            => Log.Debug("[RFID-Hopeland] PortConnecting: {ConnId}", connId);

        /// <summary>SDK gọi khi port đóng — kích hoạt reconnect.</summary>
        public void PortClosing(string connId)
        {
            Log.Warning("[RFID-Hopeland] PortClosing: {ConnId}", connId);
            _connId = null;
            Disconnected?.Invoke();
        }

        /// <summary>SDK gọi cho các sự kiện upload chung.</summary>
        public void EventUpload(RFIDReaderAPI.Models.CallBackEnum callBackType, object param)
        {
            Log.Information("[RFID-Hopeland] Callback EventUpload: Type={Type}, ParamType={ParamType}",
                callBackType, param?.GetType().FullName);

            if (callBackType == RFIDReaderAPI.Models.CallBackEnum.Tag && param is Tag_Model tagModel)
            {
                OutPutTags(tagModel);
            }
        }

        // =========================================================================
        // HEARTBEAT WATCHDOG
        // =========================================================================

        private void StartHeartbeat()
        {
            _heartbeatCts?.Cancel();
            _heartbeatCts = new CancellationTokenSource();
            var token = _heartbeatCts.Token;

            System.Threading.Tasks.Task.Run(async () =>
            {
                while (!token.IsCancellationRequested && !_disposed)
                {
                    try
                    {
                        await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(10), token);
                        if (token.IsCancellationRequested || _disposed) break;

                        if (!string.IsNullOrEmpty(_connId))
                        {
                            bool alive = RFIDReader.CheckConnect(_connId);
                            if (!alive)
                            {
                                Log.Warning("[RFID-Hopeland] ⚠️ Watchdog Heartbeat phát hiện mất kết nối hoặc firmware bị treo tại {ConnId}. Kích hoạt phục hồi...", _connId);
                                string deadConn = _connId;
                                _connId = null;
                                _isHardwareInventoryActive = false;
                                try { RFIDReader.CloseConn(deadConn); } catch { }
                                Disconnected?.Invoke();
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[RFID-Hopeland] Lỗi trong vòng lặp Heartbeat tại {ConnId}", _connId);
                    }
                }
            }, token);
        }

        // =========================================================================
        // CLEANUP
        // =========================================================================

        private void SafeClose()
        {
            try
            {
                _heartbeatCts?.Cancel();
                _heartbeatCts = null;

                if (!string.IsNullOrEmpty(_connId))
                {
                    // Dừng đọc trước khi đóng kết nối nếu phần cứng đang inventory
                    if (_isHardwareInventoryActive)
                    {
                        try { RFIDReader._RFIDConfig.Stop(_connId); } catch { }
                        _isHardwareInventoryActive = false;
                    }
                    RFIDReader.CloseConn(_connId);
                    Log.Information("[RFID-Hopeland] Đã đóng kết nối {ConnId}", _connId);
                    _connId = null;
                }
            }
            catch (Exception ex)
            {
                Log.Warning("[RFID-Hopeland] Lỗi khi đóng kết nối: {Msg}", ex.Message);
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SafeClose();
        }
    }
}
