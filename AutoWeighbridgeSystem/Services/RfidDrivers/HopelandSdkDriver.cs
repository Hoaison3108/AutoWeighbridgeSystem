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
        private long _lastActivityUtcTicks = DateTime.UtcNow.Ticks;
        private long _lastGetEpcFailUtcTicks = 0;
        private readonly object _driverLock = new();
        private CancellationTokenSource? _heartbeatCts;

        /// <summary>Lưu thời điểm lần cuối phát event cho từng EPC.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _epcCooldown = new();

        // =========================================================================
        // IRfidReaderDriver
        // =========================================================================

        /// <inheritdoc/>
        public string DriverName => "HopelandSDK";

        /// <inheritdoc/>
        public bool IsReading => _isReading && _isHardwareInventoryActive;

        /// <inheritdoc/>
        public event Action<string>? CardDetected;

        /// <inheritdoc/>
        public event Action? Disconnected;

        /// <inheritdoc/>
        /// <remarks>
        /// <paramref name="comPort"/> phải là tên COM đơn giản (ví dụ: "COM7").
        /// <paramref name="readerAddress"/> là địa chỉ đầu đọc trên bus RS485 (cấu hình trong appsettings.json, mặc định: 1).
        /// Driver ưu tiên RS485 (<c>Create485Conn</c> + <c>CheckConnect</c>). Nếu thất bại, fallback về RS232 (<c>CreateSerialConn</c> + <c>CheckConnect</c>).
        /// </remarks>
        public void Open(string comPort, int baudRate, int readerAddress = 1)
        {
            bool isConnected = false;
            string connParam = "";

            // 1. Thử kết nối RS485 với địa chỉ đầu đọc được cấu hình (và xác thực bằng CheckConnect ngay)
            string rs485Param = $"{readerAddress}:{comPort}:{baudRate}";
            Log.Information("[RFID-Hopeland] Thử kết nối RS485 (Địa chỉ: {Addr}, Cổng: {Port}, BaudRate: {Baud})", readerAddress, comPort, baudRate);
            if (RFIDReader.Create485Conn(rs485Param, this, this))
            {
                if (RFIDReader.CheckConnect(rs485Param))
                {
                    connParam = rs485Param;
                    isConnected = true;
                }
                else
                {
                    Log.Warning("[RFID-Hopeland] Mở cổng RS485 {Param} được nhưng thiết bị không phản hồi CheckConnect. Đóng để thử RS232...", rs485Param);
                    try { RFIDReader.CloseConn(rs485Param); } catch { }
                }
            }

            // 2. Fallback về Serial/RS232 chuẩn nếu RS485 thất bại hoặc không phản hồi
            if (!isConnected)
            {
                string serialParam = $"{comPort}:{baudRate}";
                Log.Warning("[RFID-Hopeland] Thử fallback về Serial/RS232 chuẩn ({Param})...", serialParam);
                if (RFIDReader.CreateSerialConn(serialParam, this))
                {
                    if (RFIDReader.CheckConnect(serialParam))
                    {
                        connParam = serialParam;
                        isConnected = true;
                    }
                    else
                    {
                        Log.Warning("[RFID-Hopeland] Mở cổng RS232 {Param} được nhưng thiết bị không phản hồi CheckConnect.", serialParam);
                        try { RFIDReader.CloseConn(serialParam); } catch { }
                    }
                }
            }

            if (!isConnected)
                throw new InvalidOperationException($"[RFID-Hopeland] Không thể kết nối hoặc không nhận được phản hồi từ đầu đọc tại {comPort} (BaudRate {baudRate}, Addr {readerAddress}).");

            lock (_driverLock)
            {
                _connId = connParam;
                _isHardwareInventoryActive = false;
                _isReading = false;
                Interlocked.Exchange(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
            }

            Log.Information("[RFID-Hopeland] Đã kết nối thành công tại {ConnId}. (Trạng thái: Tạm dừng / Đợi lệnh quét)", _connId);

            // Khởi động Watchdog Heartbeat thông minh (tránh xung đột RS485 khi đang Inventory)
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
            lock (_driverLock)
            {
                if (string.IsNullOrEmpty(_connId)) return;

                // [SOFTWARE GATING] Chỉ gọi GetEPC kích hoạt sóng phần cứng 1 lần duy nhất
                if (!_isHardwareInventoryActive)
                {
                    // Chống spam lệnh GetEPC liên tục nếu phần cứng vừa trả lỗi (giãn cách tối thiểu 3 giây)
                    long lastFailTicks = Interlocked.Read(ref _lastGetEpcFailUtcTicks);
                    if (lastFailTicks > 0 && (DateTime.UtcNow - new DateTime(lastFailTicks, DateTimeKind.Utc)).TotalSeconds < 3)
                    {
                        return;
                    }

                    // S130L là đầu đọc tích hợp chỉ có 1 ăng-ten vật lý ở cổng số 1
                    int result = RFIDReader._Tag6C.GetEPC(_connId, eAntennaNo._1, eReadType.Inventory);
                    if (result != 0)
                    {
                        Log.Warning("[RFID-Hopeland] GetEPC lần 1 trả về mã lỗi {Code} tại {ConnId}. Gửi Stop làm sạch trạng thái và thử lại...", result, _connId);
                        try { RFIDReader._RFIDConfig.Stop(_connId); } catch { }
                        Thread.Sleep(80);
                        result = RFIDReader._Tag6C.GetEPC(_connId, eAntennaNo._1, eReadType.Inventory);
                    }

                    if (result != 0)
                    {
                        Interlocked.Exchange(ref _lastGetEpcFailUtcTicks, DateTime.UtcNow.Ticks);
                        Log.Warning("[RFID-Hopeland] GetEPC trả về mã lỗi {Code} sau khi retry — Không thể bật sóng phần cứng tại {ConnId}.", result, _connId);
                        _isHardwareInventoryActive = false;
                        _isReading = false;
                        return;
                    }

                    Interlocked.Exchange(ref _lastGetEpcFailUtcTicks, 0);
                    _isHardwareInventoryActive = true;
                    Log.Information("[RFID-Hopeland] Đã kích hoạt sóng phần cứng Inventory tại {ConnId}", _connId);
                }

                _isReading = true;
                Log.Information("[RFID-Hopeland] MỞ CỔNG PHẦN MỀM (ResumeReading - Software Gate Open) tại {ConnId}", _connId);
            }
        }

        /// <inheritdoc/>
        public void PauseReading()
        {
            lock (_driverLock)
            {
                if (string.IsNullOrEmpty(_connId)) return;

                // [SOFTWARE GATING] Chặn mềm bằng cờ _isReading trong bộ nhớ, tuyệt đối KHÔNG gọi Stop() xuống phần cứng
                // Tránh spam lệnh qua RS485 làm tràn buffer và treo firmware đầu đọc Hopeland
                _isReading = false;
                Log.Information("[RFID-Hopeland] KHÓA CỔNG PHẦN MỀM (PauseReading - Software Gate Closed) tại {ConnId}", _connId);
            }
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
                Interlocked.Exchange(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
            }

            if (!_isReading) return;

            // Bỏ qua nếu tag lỗi hoặc EPC rỗng
            if (tag_Model == null || tag_Model.Result != 0x00) return;
            if (string.IsNullOrWhiteSpace(tag_Model.EPC)) return;

            string epc = tag_Model.EPC.Replace(" ", "").ToUpperInvariant();
            if (string.IsNullOrEmpty(epc)) return;

            // Chống dội thẻ (Deduplication) ở tầng driver — chỉ ghi log sau khi vượt cooldown để tránh phình ổ đĩa (PLAN-340)
            DateTime now = DateTime.UtcNow;
            if (_epcCooldown.TryGetValue(epc, out DateTime lastTime))
            {
                if ((now - lastTime).TotalMilliseconds < EpcCooldownMs)
                {
                    return; // Vẫn trong thời gian cooldown cho thẻ này -> Bỏ qua im lặng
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
            CancellationTokenSource? ctsToDispose;
            lock (_driverLock)
            {
                _connId = null;
                _isHardwareInventoryActive = false;
                _isReading = false;
                ctsToDispose = _heartbeatCts;
                _heartbeatCts = null;
            }
            try { ctsToDispose?.Cancel(); } catch { }
            try { ctsToDispose?.Dispose(); } catch { }
            Disconnected?.Invoke();
        }

        /// <summary>SDK gọi cho các sự kiện upload chung.</summary>
        public void EventUpload(RFIDReaderAPI.Models.CallBackEnum callBackType, object param)
        {
            Interlocked.Exchange(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
            Log.Debug("[RFID-Hopeland] Callback EventUpload: Type={Type}, ParamType={ParamType}",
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
            CancellationTokenSource? oldCts;
            var newCts = new CancellationTokenSource();
            lock (_driverLock)
            {
                oldCts = _heartbeatCts;
                _heartbeatCts = newCts;
            }
            try { oldCts?.Cancel(); } catch { }
            try { oldCts?.Dispose(); } catch { }

            var token = newCts.Token;

            System.Threading.Tasks.Task.Run(async () =>
            {
                int consecutiveFailures = 0;

                while (!token.IsCancellationRequested && !_disposed)
                {
                    try
                    {
                        // [PLAN-337] Giãn chu kỳ kiểm tra lên 30 giây để tránh gây nhiễu bus RS485
                        await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(30), token);
                        if (token.IsCancellationRequested || _disposed) break;

                        var lastActivity = new DateTime(Interlocked.Read(ref _lastActivityUtcTicks), DateTimeKind.Utc);
                        if ((DateTime.UtcNow - lastActivity).TotalSeconds < 30)
                        {
                            consecutiveFailures = 0;
                            continue;
                        }

                        // [PLAN-343] Khi Always-Ready không có thẻ đọc trong 30s, chủ động kiểm tra sống/chết an toàn:
                        // tạm Stop -> CheckConnect -> bật lại GetEPC nếu còn sống.
                        bool alive = false;
                        string? checkedConnId = null;
                        lock (_driverLock)
                        {
                            if (string.IsNullOrEmpty(_connId) || _disposed) break;
                            checkedConnId = _connId;
                            bool wasInventory = _isHardwareInventoryActive;

                            if (wasInventory)
                            {
                                try { RFIDReader._RFIDConfig.Stop(checkedConnId); } catch { }
                                Thread.Sleep(50);
                            }

                            alive = RFIDReader.CheckConnect(checkedConnId);

                            if (alive && wasInventory)
                            {
                                int epcRes = RFIDReader._Tag6C.GetEPC(checkedConnId, eAntennaNo._1, eReadType.Inventory);
                                if (epcRes != 0)
                                {
                                    Log.Warning("[RFID-Hopeland] Heartbeat bật lại GetEPC thất bại (mã {Code}) tại {ConnId}. Thử lại...", epcRes, checkedConnId);
                                    try { RFIDReader._RFIDConfig.Stop(checkedConnId); } catch { }
                                    Thread.Sleep(80);
                                    epcRes = RFIDReader._Tag6C.GetEPC(checkedConnId, eAntennaNo._1, eReadType.Inventory);
                                }

                                if (epcRes != 0)
                                {
                                    _isHardwareInventoryActive = false;
                                    alive = false;
                                }
                            }
                        }

                        if (alive)
                        {
                            Interlocked.Exchange(ref _lastActivityUtcTicks, DateTime.UtcNow.Ticks);
                            consecutiveFailures = 0;
                            continue;
                        }

                        consecutiveFailures++;
                        Log.Warning("[RFID-Hopeland] Heartbeat CheckConnect thất bại lần {Count}/3 tại {ConnId}.", consecutiveFailures, checkedConnId);

                        // Yêu cầu 3 lần thất bại liên tiếp mới kết luận mất kết nối (tránh ngắt nhầm do nhiễu tức thời)
                        if (consecutiveFailures >= 3)
                        {
                            Log.Warning("[RFID-Hopeland] ⚠️ Watchdog Heartbeat phát hiện mất kết nối sau 3 lần thử tại {ConnId}. Kích hoạt phục hồi...", checkedConnId);
                            string? deadConn;
                            lock (_driverLock)
                            {
                                deadConn = _connId;
                                _connId = null;
                                _isHardwareInventoryActive = false;
                                _isReading = false;
                            }
                            if (!string.IsNullOrEmpty(deadConn))
                            {
                                CloseSdkConnectionWithTimeout(deadConn, stopInventoryFirst: false);
                            }
                            Disconnected?.Invoke();
                            break;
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

        private static void CloseSdkConnectionWithTimeout(string connId, bool stopInventoryFirst, int timeoutMs = 1500)
        {
            var closeTask = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (stopInventoryFirst)
                    {
                        try { RFIDReader._RFIDConfig.Stop(connId); } catch { }
                    }
                    RFIDReader.CloseConn(connId);
                }
                catch { }
            });

            try
            {
                if (!closeTask.Wait(timeoutMs))
                {
                    Log.Warning("[RFID-Hopeland] Đóng kết nối {ConnId} quá thời gian ({Timeout}ms) — bỏ qua chờ để tránh treo luồng.", connId, timeoutMs);
                }
            }
            catch { }
        }

        private void SafeClose()
        {
            try
            {
                CancellationTokenSource? ctsToDispose;
                string? connToClose;
                bool wasInventory;
                lock (_driverLock)
                {
                    ctsToDispose = _heartbeatCts;
                    _heartbeatCts = null;
                    connToClose = _connId;
                    wasInventory = _isHardwareInventoryActive;
                    _connId = null;
                    _isHardwareInventoryActive = false;
                    _isReading = false;
                }

                try { ctsToDispose?.Cancel(); } catch { }
                try { ctsToDispose?.Dispose(); } catch { }

                if (!string.IsNullOrEmpty(connToClose))
                {
                    CloseSdkConnectionWithTimeout(connToClose, wasInventory);
                    Log.Information("[RFID-Hopeland] Đã đóng kết nối {ConnId}", connToClose);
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
