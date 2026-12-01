using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Services.RfidDrivers;
using Serilog;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Dịch vụ quản lý nhiều đầu đọc thẻ RFID cùng lúc.
    /// Mỗi đầu đọc được gán một vai trò (<see cref="Models.ReaderRoles"/>):
    /// ScaleIn (xe vào), ScaleOut (xe ra), Desk (bàn điều hành).
    /// <para>
    /// <b>Driver-based:</b> Loại phần cứng được trừu tượng hóa qua <see cref="IRfidReaderDriver"/>.
    /// Thay đổi loại đầu đọc chỉ cần đổi <c>DriverType</c> trong <c>appsettings.json</c>,
    /// không cần sửa code.
    /// </para>
    /// <para>
    /// <b>Auto-Reconnect:</b> Mỗi đầu đọc có watchdog độc lập. Khi mất kết nối,
    /// service tự thử lại với backoff 5s → 5s → 10s → 30s → 60s.
    /// </para>
    /// </summary>
    public class RfidMultiService : IDisposable
    {
        // =========================================================================
        // INNER CLASS — trạng thái mỗi đầu đọc
        // =========================================================================

        private sealed class RfidReaderEntry
        {
            public string RoleName { get; }
            public string ComPort { get; }
            public int BaudRate { get; }
            public int ReaderAddress { get; }

            public IRfidReaderDriver? Driver { get; set; }
            public volatile bool IsReconnecting;
            public CancellationTokenSource ReconnectCts = new();

            public RfidReaderEntry(string roleName, string comPort, int baudRate, int readerAddress = 1)
            {
                RoleName = roleName;
                ComPort = comPort;
                BaudRate = baudRate;
                ReaderAddress = readerAddress;
            }
        }

        // =========================================================================
        // STATE
        // =========================================================================

        private readonly List<RfidReaderEntry> _readers = new();
        private readonly RfidDriverFactory _driverFactory = new();
        private string _driverType = "SerialHf";

        /// <summary>Trạng thái hiện tại: Các đầu đọc tự động (ScaleIn/ScaleOut) có đang được kích hoạt quét hay không.</summary>
        public bool IsAutoReadersActive { get; private set; } = false;

        private static readonly int[] ReconnectDelaysSeconds = { 2, 5, 10, 30, 60 };

        // =========================================================================
        // PUBLIC API
        // =========================================================================

        /// <summary>Số đầu đọc đang được quản lý (bao gồm đang reconnect).</summary>
        public int ActiveReaderCount => _readers.Count;

        /// <summary>Vai trò của các đầu đọc đang kết nối thành công.</summary>
        public IReadOnlyList<string> ConnectedReaderRoles
        {
            get
            {
                lock (_readers)
                {
                    return _readers
                        .Where(r => r.Driver != null && !r.IsReconnecting)
                        .Select(r => r.RoleName)
                        .ToList();
                }
            }
        }

        // =========================================================================
        // EVENTS
        // =========================================================================

        /// <summary>
        /// Phát ra khi có đầu đọc nhận được mã thẻ hợp lệ.
        /// Tham số: <c>(readerRole, cleanCardId)</c>.
        /// </summary>
        public event Action<string, string>? CardRead;

        /// <summary>Phát ra khi một đầu đọc mất kết nối. Tham số: roleName.</summary>
        public event Action<string>? ReaderDisconnected;

        /// <summary>Phát ra khi một đầu đọc kết nối lại thành công. Tham số: roleName.</summary>
        public event Action<string>? ReaderReconnected;

        /// <summary>Phát ra khi trạng thái quét UHF tự động thay đổi (Ngủ/Thức).</summary>
        public event Action<bool>? AutoReadersStateChanged;

        // =========================================================================
        // KHỞI TẠO
        // =========================================================================

        /// <summary>
        /// Gọi sau khi Coordinator đã subscribe events để replay trạng thái kết nối hiện tại.
        /// </summary>
        public void NotifyInitialStatus()
        {
            lock (_readers)
            {
                foreach (var entry in _readers.Where(r => r.Driver != null && !r.IsReconnecting))
                    ReaderReconnected?.Invoke(entry.RoleName);
            }
        }

        /// <summary>
        /// Thêm và khởi động một đầu đọc mới với driver hiện tại.
        /// </summary>
        public void AddReader(string roleName, string comPort, int baudRate, int readerAddress = 1)
        {
            if (string.IsNullOrWhiteSpace(comPort) || comPort == "None")
            {
                Log.Information("[RFID] Đầu đọc {Role} = 'None'. Bỏ qua.", roleName);
                return;
            }

            var entry = new RfidReaderEntry(roleName, comPort, baudRate, readerAddress);
            lock (_readers) { _readers.Add(entry); }

            // Mở driver trong background — không block UI/Startup
            Task.Run(() => InitializeDriver(entry));
        }

        /// <summary>Đóng và giải phóng tất cả đầu đọc đang hoạt động.</summary>
        public void CloseAll()
        {
            List<RfidReaderEntry> snapshot;
            lock (_readers) { snapshot = new List<RfidReaderEntry>(_readers); }

            foreach (var entry in snapshot)
            {
                entry.ReconnectCts.Cancel();
                SafeCloseDriver(entry);
            }

            lock (_readers) { _readers.Clear(); }
        }

        /// <summary>
        /// Khởi động lại tất cả đầu đọc với thông số và driver type mới.
        /// <para>
        /// Vì <see cref="RfidMultiService"/> là Singleton, subscriber của <see cref="CardRead"/>
        /// vẫn còn nguyên — không cần thay đổi ở Coordinator hay ViewModel.
        /// </para>
        /// </summary>
        public void ReinitializeReaders(
            string? inPort, int inBaud, int inAddr,
            string? outPort, int outBaud, int outAddr,
            string? deskPort, int deskBaud, int deskAddr,
            string driverType = "SerialHf")
        {
            Log.Information("[RFID] Reinitialize với driver '{Type}'...", driverType);
            _driverType = driverType;
            CloseAll();

            if (!string.IsNullOrEmpty(deskPort) && deskPort != "None") AddReader(Models.ReaderRoles.Desk, deskPort, deskBaud, deskAddr);
            if (!string.IsNullOrEmpty(inPort)   && inPort   != "None") AddReader(Models.ReaderRoles.ScaleIn,  inPort,   inBaud,  inAddr);
            if (!string.IsNullOrEmpty(outPort)  && outPort  != "None") AddReader(Models.ReaderRoles.ScaleOut, outPort,  outBaud, outAddr);

            Log.Information("[RFID] Hoàn tất — {Count} đầu đọc ({Type}).", _readers.Count, driverType);
        }

        // =========================================================================
        // DRIVER LIFECYCLE
        // =========================================================================

        private void InitializeDriver(RfidReaderEntry entry)
        {
            try
            {
                SafeCloseDriver(entry);

                var driver = _driverFactory.Create(_driverType);

                // Subscribe events trước khi Open để không miss event
                driver.CardDetected += cardId => CardRead?.Invoke(entry.RoleName, cardId);
                driver.Disconnected += () => HandleDriverDisconnect(entry);

                driver.Open(entry.ComPort, entry.BaudRate, entry.ReaderAddress);
                entry.Driver = driver;

                // Áp dụng trạng thái thức/ngủ tương ứng với từng loại đầu đọc
                bool shouldResume = (entry.RoleName == Models.ReaderRoles.Desk)
                    ? _isDeskReaderRequestedActive
                    : IsAutoReadersActive;

                if (shouldResume)
                    driver.ResumeReading();
                else
                    driver.PauseReading();

                Log.Information("[RFID] ✅ [{Role}] Driver '{Type}' tại {Port} (Addr:{Addr}) đã sẵn sàng.",
                    entry.RoleName, _driverType, entry.ComPort, entry.ReaderAddress);
                ReaderReconnected?.Invoke(entry.RoleName);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[RFID] ❌ [{Role}] Không thể khởi tạo driver tại {Port}. Kích hoạt tự động kết nối lại...",
                    entry.RoleName, entry.ComPort);
                SafeCloseDriver(entry);
                ReaderDisconnected?.Invoke(entry.RoleName);
                if (!entry.IsReconnecting)
                {
                    entry.IsReconnecting = true;
                    StartReconnectLoop(entry);
                }
            }
        }

        private void SafeCloseDriver(RfidReaderEntry entry)
        {
            try
            {
                entry.Driver?.Close();
                entry.Driver?.Dispose();
                entry.Driver = null;
            }
            catch { }
        }

        /// <summary>
        /// Bật/Tắt chế độ quét của các đầu đọc ngoài trạm cân (ScaleIn, ScaleOut).
        /// <para>
        /// <b>KHÔNG điều khiển Desk reader</b> — Desk có vòng đời độc lập do
        /// <see cref="SetDeskReaderActive"/> quản lý, giúp Desk luôn sẵn sàng
        /// nhận thẻ ngay cả khi cân không có xe.
        /// </para>
        /// </summary>
        private bool _isDeskReaderRequestedActive = false;

        /// <summary>
        /// Bật/Tắt chế độ quét của các đầu đọc ngoài trạm cân (ScaleIn, ScaleOut).
        /// Tự động phát hiện và phục hồi nếu bất kỳ driver nào bị lệch trạng thái thực tế (<see cref="IRfidReaderDriver.IsReading"/>).
        /// </summary>
        public void SetAutoReadersActive(bool isActive, bool forceSync = false)
        {
            List<RfidReaderEntry> autoReaders;
            lock (_readers)
            {
                autoReaders = _readers.Where(r => r.Driver != null && r.RoleName != Models.ReaderRoles.Desk).ToList();
            }

            bool stateChanged = IsAutoReadersActive != isActive;
            bool hasDesyncedDriver = autoReaders.Any(r => r.Driver!.IsReading != isActive);

            if (!stateChanged && !forceSync && !hasDesyncedDriver)
            {
                return;
            }

            Log.Information("[UHF-DEBUG] SetAutoReadersActive({IsActive}, forceSync={ForceSync}). OldState={OldState}, Desynced={Desynced}",
                isActive, forceSync, IsAutoReadersActive, hasDesyncedDriver);

            IsAutoReadersActive = isActive;

            if (stateChanged || forceSync)
            {
                Log.Information("[UHF-DEBUG] Kích hoạt sự kiện AutoReadersStateChanged({IsActive})", isActive);
                AutoReadersStateChanged?.Invoke(isActive);
            }

            Log.Information("[UHF-DEBUG] Áp dụng trạng thái cho {Count} đầu đọc anten tự động.", autoReaders.Count);
            foreach (var entry in autoReaders)
            {
                if (!forceSync && entry.Driver!.IsReading == isActive) continue;

                if (isActive)
                {
                    Log.Information("[UHF-DEBUG] Kích hoạt phát sóng quét thẻ (ResumeReading) trên COM Port: {Port} cho vai trò: {Role}", entry.ComPort, entry.RoleName);
                    entry.Driver!.ResumeReading();
                }
                else
                {
                    Log.Information("[UHF-DEBUG] Tạm dừng phát sóng quét thẻ (PauseReading) trên COM Port: {Port} cho vai trò: {Role}", entry.ComPort, entry.RoleName);
                    entry.Driver!.PauseReading();
                }
            }
        }
 
        /// <summary>
        /// Bật/Tắt riêng đầu đọc Desk (bàn điều hành / vị trí tài xế quẹt thẻ).
        /// </summary>
        public void SetDeskReaderActive(bool isActive)
        {
            _isDeskReaderRequestedActive = isActive;
            lock (_readers)
            {
                var desk = _readers.FirstOrDefault(r =>
                    r.RoleName == Models.ReaderRoles.Desk && r.Driver != null);
 
                if (desk == null) return;
 
                if (isActive)
                    desk.Driver!.ResumeReading();
                else
                    desk.Driver!.PauseReading();
            }
        }

        // =========================================================================
        // AUTO-RECONNECT
        // =========================================================================

        private void HandleDriverDisconnect(RfidReaderEntry entry)
        {
            if (entry.IsReconnecting) return;
            entry.IsReconnecting = true;

            Log.Warning("[RFID] Mất kết nối [{Role}] tại {Port}. Bắt đầu reconnect...",
                entry.RoleName, entry.ComPort);

            SafeCloseDriver(entry);
            ReaderDisconnected?.Invoke(entry.RoleName);
            StartReconnectLoop(entry);
        }

        private void StartReconnectLoop(RfidReaderEntry entry)
        {
            entry.ReconnectCts.Cancel();
            entry.ReconnectCts = new CancellationTokenSource();
            var token = entry.ReconnectCts.Token;

            Task.Run(async () =>
            {
                int attempt = 0;

                while (!token.IsCancellationRequested)
                {
                    if (string.IsNullOrEmpty(entry.ComPort) || entry.ComPort == "None") break;

                    int delaySec = ReconnectDelaysSeconds[Math.Min(attempt, ReconnectDelaysSeconds.Length - 1)];
                    Log.Information("[RFID] [{Role}] Thử lại lần {N} sau {D}s...", entry.RoleName, attempt + 1, delaySec);

                    try { await Task.Delay(TimeSpan.FromSeconds(delaySec), token); }
                    catch (OperationCanceledException) { break; }

                    if (token.IsCancellationRequested) break;

                    IRfidReaderDriver? driver = null;
                    try
                    {
                        driver = _driverFactory.Create(_driverType);
                        driver.CardDetected += cardId => CardRead?.Invoke(entry.RoleName, cardId);
                        driver.Disconnected += () => HandleDriverDisconnect(entry);

                        driver.Open(entry.ComPort, entry.BaudRate, entry.ReaderAddress);
                        entry.Driver = driver;
                        entry.IsReconnecting = false;

                        // Áp dụng trạng thái thức/ngủ tương ứng với từng loại đầu đọc
                        bool shouldResume = (entry.RoleName == Models.ReaderRoles.Desk) 
                            ? _isDeskReaderRequestedActive 
                            : IsAutoReadersActive;

                        if (shouldResume)
                            driver.ResumeReading();
                        else
                            driver.PauseReading();

                        Log.Information("[RFID] ✅ [{Role}] Reconnect thành công tại {Port} (Addr:{Addr}, lần {N}).",
                            entry.RoleName, entry.ComPort, entry.ReaderAddress, attempt + 1);
                        ReaderReconnected?.Invoke(entry.RoleName);
                        return;
                    }
                    catch (Exception ex)
                    {
                        try { driver?.Dispose(); } catch { }
                        Log.Debug("[RFID] [{Role}] Lần {N} thất bại: {Msg}", entry.RoleName, attempt + 1, ex.Message);
                    }

                    attempt++;
                }

                entry.IsReconnecting = false;
            }, token);
        }

        // =========================================================================
        // CLEANUP
        // =========================================================================

        /// <inheritdoc/>
        public void Dispose() => CloseAll();
    }
}