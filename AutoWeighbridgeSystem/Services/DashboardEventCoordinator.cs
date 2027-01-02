using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using AutoWeighbridgeSystem.Models;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Điều phối các sự kiện phần cứng (Cân + RFID) và chuyển đổi chúng thành
    /// các hành động cấp cao để ViewModel phản ứng. ViewModel không cần biết
    /// cách đầu cân hay RFID hoạt động — chỉ cần phản ứng với các event từ đây.
    /// </summary>
    public sealed class DashboardEventCoordinator : IDisposable
    {
        // =========================================================================
        // DEPENDENCIES
        // =========================================================================
        private readonly ScaleService _scaleService;
        private readonly RfidMultiService _rfidService;
        private readonly DashboardWorkflowService _dashboardWorkflow;
        private readonly HardwareWatchdogService _hardwareWatchdog;
        private readonly AlarmService _alarmService;
        private readonly SignalLightService _signalLightService;
        private readonly IConfiguration _configuration;
        private readonly MonitorTelemetryService? _monitorTelemetry;

        // =========================================================================
        // CẤU HÌNH (đọc từ appsettings — tách ra khỏi ViewModel)
        // =========================================================================
        private int _queueTimeoutSeconds = 45;
        private int _hardwareWatchdogSeconds = 5;

        // =========================================================================
        // STATE DELEGATES — ViewModel cung cấp giá trị hiện tại qua Func<>
        // Dùng Func thay vì tham chiếu trực tiếp để tránh coupling và thread-safe
        // =========================================================================
        private Func<bool> _getIsAutoMode = () => true;
        private Func<bool> _getIsWeightLocked = () => false;
        private Func<bool> _getIsProcessingSave = () => false;
        private Func<string> _getSelectedProductName = () => "Hàng hóa";
        private Func<bool> _getIsOnePassMode = () => false;

        /// <summary>Cờ đảm bảo chỉ subscribe hardware events một lần duy nhất.</summary>
        private bool _started = false;

        /// <summary>Cờ: đã nhận được dữ liệu từ đầu cân lần đầu (port open ≠ thiết bị kết nối thật).</summary>
        private volatile bool _scaleDataReceived = false;
        private HardwareConnectionStatus? _lastBroadcastedScaleStatus;
        private DateTime _lastSilentForceReconnectUtc = DateTime.MinValue;
        private readonly object _scaleStatusLock = new();

        /// <summary>Cờ: đang có tải trọng hợp lệ đè lên cân (> MinWeightThreshold).</summary>
        private volatile bool _isScaleOccupied = false;

        // =========================================================================
        // EVENTS — ViewModel lắng nghe và phản ứng
        // =========================================================================

        /// <summary>Kích hoạt khi thuật toán quyết định cần lưu phiếu cân tự động.</summary>
        public event Func<decimal, PendingVehicleData, Task>? AutoSaveRequested;

        /// <summary>Kích hoạt khi cần xóa form và reset về trạng thái ban đầu.</summary>
        public event Action<string>? FormResetRequested;

        /// <summary>Kích hoạt khi cần hiển thị thông báo lên màn hình Camera.</summary>
        public event Action<string, bool>? CameraMessageRequested;  // (message, autoHide)

        /// <summary>Kích hoạt khi đầu đọc RFID bắt được thẻ hợp lệ (không phải Desk).</summary>
        public event Action<string, string>? RfidCaptured;  // (cardId, locationLabel)

        /// <summary>Kích hoạt khi cần bắt đầu đếm ngược timeout cho xe đang chờ.</summary>
        public event Action? PendingTimeoutStartRequested;

        /// <summary>Kích hoạt khi trạng thái Ngủ/Thức của hệ thống UHF RFID thay đổi.</summary>
        public event Action<bool>? RfidScanningStateChanged;

        /// <summary>
        /// Kích hoạt khi trạng thái kết nối của một thiết bị phần cứng thay đổi.
        /// Tham số: <c>(string device, HardwareConnectionStatus status)</c>.<br/>
        /// Device names: <c>"Scale"</c> | <c>"ScaleIn"</c> | <c>"ScaleOut"</c> | <c>"Desk"</c> | <c>"Camera"</c>.
        /// </summary>
        public event Action<string, HardwareConnectionStatus>? HardwareStatusChanged;

        // =========================================================================
        // CONSTRUCTOR
        // =========================================================================
        public DashboardEventCoordinator(
            ScaleService scaleService,
            RfidMultiService rfidService,
            DashboardWorkflowService dashboardWorkflow,
            HardwareWatchdogService hardwareWatchdog,
            AlarmService alarmService,
            SignalLightService signalLightService,
            IConfiguration configuration,
            MonitorTelemetryService? monitorTelemetry = null)
        {
            _scaleService = scaleService;
            _rfidService = rfidService;
            _dashboardWorkflow = dashboardWorkflow;
            _hardwareWatchdog = hardwareWatchdog;
            _alarmService = alarmService;
            _signalLightService = signalLightService;
            _configuration = configuration;
            _monitorTelemetry = monitorTelemetry;

            LoadConfiguration(configuration);
        }

        private void LoadConfiguration(IConfiguration configuration)
        {
            if (int.TryParse(configuration["ScaleSettings:QueueTimeoutSeconds"], out int qt))
                _queueTimeoutSeconds = qt;
            if (int.TryParse(configuration["ScaleSettings:HardwareWatchdogSeconds"], out int wd))
                _hardwareWatchdogSeconds = Math.Max(3, wd);
        }

        // =========================================================================
        // PUBLIC API
        // =========================================================================

        /// <summary>
        /// Khởi động Coordinator: subscribe hardware events và watchdog.
        /// An toàn khi gọi nhiều lần: chỉ subscribe một lần duy nhất (được bảo vệ bởi _started).
        /// Lần gọi sau chỉ cập nhật Func delegates, không subscribe lại.
        /// <para>
        /// App.xaml.cs gọi đầu tiên với defaults từ config để đảm bảo hoạt động từ mọi view.
        /// DashboardViewModel gọi sau bằng UpdateStateDelegates() để cập nhật state thực tế.
        /// </para>
        /// </summary>
        public void Start(
            Func<bool> getIsAutoMode,
            Func<bool> getIsWeightLocked,
            Func<bool> getIsProcessingSave,
            Func<string> getSelectedProductName,
            Func<bool> getIsOnePassMode)
        {
            // Cập nhật delegates (luôn được cập nhật, dù đã start hay chưa)
            _getIsAutoMode          = getIsAutoMode;
            _getIsWeightLocked      = getIsWeightLocked;
            _getIsProcessingSave    = getIsProcessingSave;
            _getSelectedProductName = getSelectedProductName;
            _getIsOnePassMode       = getIsOnePassMode;

            if (_started) return; // Chỉ subscribe hardware events một lần
            _started = true;

            _scaleService.WeightChanged          += OnScaleWeightChanged;
            _rfidService.CardRead                 += OnRfidCardRead;

            // Subscribe trạng thái kết nối phần cứng — chuyển tiếp thông báo lên UI
            _scaleService.Disconnected            += OnScaleDisconnected;
            _scaleService.Reconnected             += OnScaleReconnected;
            _scaleService.ReconnectAttempting     += OnScaleReconnectAttempting;
            _rfidService.ReaderDisconnected       += OnRfidReaderDisconnected;
            _rfidService.ReaderReconnected        += OnRfidReaderReconnected;
            _rfidService.AutoReadersStateChanged  += OnAutoReadersStateChanged;
            _signalLightService.HardwareStatusChanged += OnSignalLightHardwareStatusChanged;

            if (!_scaleService.IsDisabled)
            {
                StartHardwareWatchdog();
            }
            else
            {
                Log.Information("[COORDINATOR] Đầu cân bị vô hiệu hóa, không khởi động Watchdog.");
            }

            // Replay trạng thái ban đầu: hardware có thể đã mở port TRƯỜC khi
            // Coordinator kịp subscribe vào events → kiểm tra trực tiếp, không qua event chain
            RefreshInitialHardwareStatus();

            Log.Information("[COORDINATOR] Coordinator đã khởi động và lắng nghe phần cứng.");
        }

        /// <summary>
        /// Cập nhật các Func delegates trạng thái từ ViewModel mà không subscribe lại events.
        /// DashboardViewModel gọi method này thay vì Start() để cung cấp state thực tế từ UI.
        /// </summary>
        public void UpdateStateDelegates(
            Func<bool> getIsAutoMode,
            Func<bool> getIsWeightLocked,
            Func<bool> getIsProcessingSave,
            Func<string> getSelectedProductName,
            Func<bool> getIsOnePassMode)
        {
            _getIsAutoMode          = getIsAutoMode;
            _getIsWeightLocked      = getIsWeightLocked;
            _getIsProcessingSave    = getIsProcessingSave;
            _getSelectedProductName = getSelectedProductName;
            _getIsOnePassMode       = getIsOnePassMode;
            Log.Information("[COORDINATOR] State delegates đã được cập nhật từ DashboardViewModel.");

            // Cập nhật lại trạng thái kết nối phần cứng lên giao diện ngay khi UI subscribe
            RefreshInitialHardwareStatus();
        }

        /// <summary>Yêu cầu bắt đầu đếm ngược pending timeout (cho xe đang chờ lên cân).</summary>
        public void RequestPendingTimeout()
        {
            _hardwareWatchdog.StartPendingTimeout(
                _queueTimeoutSeconds,
                () =>
                {
                    _dashboardWorkflow.ClearPendingData();
                    if (_scaleService.CurrentWeight < MinWeightThreshold)
                    {
                        _isScaleOccupied = false;
                        Log.Information("[COORDINATOR] Hết thời gian chờ và bàn cân trống -> Tắt sóng RFID.");
                        _rfidService.SetAutoReadersActive(false);
                    }
                    else
                    {
                        // [PLAN-337] Xe vẫn đỗ trên bàn cân: giữ sóng RFID mở để tài xế quẹt lại được ngay (tránh Deadlock)
                        Log.Information("[COORDINATOR] Hết thời gian chờ nhưng xe vẫn trên cân ({Weight}kg) -> Giữ sóng RFID mở.", _scaleService.CurrentWeight);
                        _rfidService.SetAutoReadersActive(true);
                    }
                });
        }

        /// <summary>Hủy bỏ pending timeout hiện tại (form vừa được reset).</summary>
        public void CancelPendingTimeout()
        {
            _hardwareWatchdog.CancelPendingTimeout();
        }

        /// <summary>Xóa dữ liệu xe đang chờ trong workflow.</summary>
        public void ClearPendingData() => _dashboardWorkflow.ClearPendingData();

        /// <summary>[PLAN-339] Cho biết hiện đang có xe nằm trong hàng chờ cân ổn định hay không.</summary>
        public bool HasPendingVehicle => _dashboardWorkflow.HasPendingVehicle;

        /// <summary>
        /// [PLAN-339] Đẩy thông báo/cảnh báo 1 dòng lên thanh OSD Camera của Dashboard (thread-safe).
        /// Dùng cho các dịch vụ ngầm (như BackgroundAutomationService) khi cần báo lỗi lưu tự động.
        /// </summary>
        public void NotifyCameraMessage(string message, bool autoHide = true)
        {
            Application.Current?.Dispatcher?.InvokeAsync(() =>
                CameraMessageRequested?.Invoke(message, autoHide));
        }

        /// <summary>
        /// [PLAN-337] Giải phóng toàn bộ khóa RFID (Zero-Crossing, Cooldown, Pending) và đồng bộ lại trạng thái sóng
        /// theo tải trọng hiện tại trên bàn cân (gọi khi người vận hành bấm nút LÀM MỚI).
        /// </summary>
        public void ForceResetRfidCycle()
        {
            _dashboardWorkflow.ResetAllLocks();
            CancelPendingTimeout();

            bool isOccupiedNow = _scaleService.CurrentWeight >= MinWeightThreshold;
            _isScaleOccupied = isOccupiedNow;

            if (isOccupiedNow)
            {
                Log.Information("[COORDINATOR] Làm mới thủ công khi bàn cân có tải ({Weight}kg) -> Giải phóng khóa & đánh thức RFID.", _scaleService.CurrentWeight);
                _rfidService.SetAutoReadersActive(true, forceSync: true);
            }
            else
            {
                _rfidService.SetAutoReadersActive(false);
            }
        }

        /// <summary>
        /// Đồng bộ trạng thái sau khi lưu phiếu thành công và đánh thức RFID ngay cho xe tiếp theo.
        /// Đây là logic "Chớp mắt" (Blink) để phục vụ nghiệp vụ CÂN NỐI ĐUÔI THÔNG MINH.
        /// </summary>
        public void MarkAsSaved(string? tagId, decimal weight)
        {
            // 1. Ghi nhận vào bộ não Workflow (để chốt chặn và chuẩn bị cho xe tiếp theo)
            _dashboardWorkflow.MarkAsSaved(tagId, weight);
            
            // 2. Đánh thức RFID ngay lập tức nếu bàn cân vẫn còn tải trọng (xe sau đã chờ sẵn)
            if (_scaleService.CurrentWeight >= MinWeightThreshold)
            {
                Log.Information("[COORDINATOR] Lưu phiếu xong và bàn cân còn tải -> Đánh thức RFID cho xe nối đuôi.");
                _rfidService.SetAutoReadersActive(true);
            }
        }

        /// <summary>
        /// [PLAN-342] Gỡ khóa Zero-Crossing tạm thời khi quá trình lưu phiếu thất bại.
        /// </summary>
        public void CancelInFlightSaveLock(string? tagId)
        {
            _dashboardWorkflow.CancelInFlightSaveLock(tagId);
        }

        /// <summary>Ngưỡng trọng lượng tối thiểu để xử lý (đọc từ DashboardWorkflowService).</summary>
        public decimal MinWeightThreshold => _dashboardWorkflow.MinWeightThreshold;

        // =========================================================================
        // HARDWARE EVENT HANDLERS (tách ra khỏi ViewModel)
        // =========================================================================

        private decimal _lastWeight = 0;
        private void OnScaleWeightChanged(decimal weight, bool isStable)
        {
            // Thông báo watchdog vẫn nhận được tín hiệu
            _hardwareWatchdog.NotifyScaleDataReceived();
            _monitorTelemetry?.UpdateScaleReading(weight, isStable, _dashboardWorkflow.HasPendingVehicle);
 
            // Chỉ set Online khi dữ liệu thực tế chạy vào — port open không đảm bảo thiết bị kết nối
            if (!_scaleDataReceived)
            {
                _scaleDataReceived = true;
                EmitScaleStatus(HardwareConnectionStatus.Online);
            }
 
            // 3. ĐỒNG BỘ CỔNG TRỌNG LƯỢNG & ĐÈN CHỈ THỊ UHF (STATELESS GATE — PLAN-339)
            // Phần cứng ScaleIn/ScaleOut luôn ở chế độ Always-Ready; cổng nghiệp vụ chỉ mở khi tải >= MinWeightThreshold.
            bool isOccupiedNow = weight >= MinWeightThreshold;

            if (isOccupiedNow)
            {
                if (!_isScaleOccupied || !_rfidService.IsAutoReadersActive)
                {
                    _isScaleOccupied = true;
                    Log.Information("[COORDINATOR] Bàn cân có tải ({Weight}kg >= {Min}kg) -> Mở cổng tiếp nhận thẻ chuyến mới.", weight, MinWeightThreshold);
                    _rfidService.SetAutoReadersActive(true);
                }
                else
                {
                    // Đảm bảo driver luôn ở trạng thái Always-Ready (O(1), không tốn chi phí nếu đã sẵn sàng)
                    _rfidService.EnsureAutoReadersReady();
                }
            }
            else if (_isScaleOccupied || _rfidService.IsAutoReadersActive)
            {
                // Bàn cân trống -> Tắt đèn báo sẵn sàng UHF (Stateless Gate tại OnRfidCardRead sẽ tự chặn thẻ ngoài xa)
                _isScaleOccupied = false;
                Log.Information("[COORDINATOR] Bàn cân trống (< {Min}kg) -> Đóng cổng tiếp nhận thẻ.", MinWeightThreshold);
                _rfidService.SetAutoReadersActive(false);
            }

            _lastWeight = weight;

            var decision = _dashboardWorkflow.EvaluateScaleEvent(
                weight,
                isStable,
                _getIsAutoMode(),
                _getIsProcessingSave(),
                _getIsWeightLocked());

            // Không có hành động cần thiết — bỏ qua
            if (!decision.ShouldClearPendingAndReset && !decision.ShouldSave) return;

            Application.Current?.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
            if (decision.ShouldClearPendingAndReset)
            {
                // Khi xe cũ đi xuống (khối lượng giảm mạnh), ta reset trạng thái Occupied
                // Điều này cho phép logic đánh thức RFID hoạt động cho xe tiếp theo
                _isScaleOccupied = false; 
                FormResetRequested?.Invoke(decision.CameraMessage);
                return;
            }

                    // Kiểm tra lại lần nữa trên UI thread trước khi save
                    if (_getIsProcessingSave() || _getIsWeightLocked()) return;

                    await (AutoSaveRequested?.Invoke(decision.WeightToSave, decision.PendingVehicle)
                           ?? Task.CompletedTask);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[COORDINATOR] Lỗi trong Dispatcher callback của Scale event.");
                }
            });
        }

        private void OnRfidCardRead(string readerRole, string cardId)
        {
            // Đầu đọc tại bàn (Desk) không tham gia vào luồng cân tự động và không kích đèn báo quẹt
            if (readerRole == ReaderRoles.Desk)
            {
                Application.Current?.Dispatcher?.BeginInvoke(() =>
                    HardwareStatusChanged?.Invoke(readerRole, HardwareConnectionStatus.Online));
                return;
            }

            // [PLAN-339] CHỐT 1 — STATELESS WEIGHT GATE (chạy ngay trên luồng nền, không đánh thức UI, không spam log):
            // Bàn cân trống (< MinWeightThreshold) -> Im lặng chặn tuyệt đối xe đậu ngoài xa lọt vào sóng UHF tầm xa.
            if (_scaleService.CurrentWeight < MinWeightThreshold)
            {
                return;
            }

            // [PLAN-339] CHỐT 2 — NEW CARD ID TRIGGER (Active Card Session Lock, Zero-Crossing Lock & Cooldown 3s):
            // Khi xe đỗ dưới anten UHF tầm xa bắn thẻ liên tục, chỉ cho phép đi qua duy nhất 1 lần cho mỗi ID thẻ chuyến mới.
            if (_dashboardWorkflow.ShouldIgnoreRfidRead(readerRole, cardId))
            {
                return;
            }

            Log.Information("[COORDINATOR] Nhận thẻ chuyến mới từ {Role}: {CardId} (Tải hiện tại: {Weight}kg)",
                readerRole, cardId, _scaleService.CurrentWeight);
            _monitorTelemetry?.RecordRfidAccepted(readerRole);

            // Kích hoạt đèn tín hiệu ngay khi nhận thẻ chuyến mới hợp lệ từ trạm cân (ScaleIn/ScaleOut)
            if (readerRole == ReaderRoles.ScaleIn || readerRole == ReaderRoles.ScaleOut)
            {
                _ = Task.Run(() => _signalLightService.TriggerLightAsync());
            }

            Application.Current?.Dispatcher?.InvokeAsync(async () =>
            {
                try
                {
                    HardwareStatusChanged?.Invoke(readerRole, HardwareConnectionStatus.Online);

                    // Thông báo cho ViewModel biết mã thẻ vừa đọc được
                    RfidCaptured?.Invoke(cardId, $"Mã thẻ RFID (Nhận từ {readerRole}):");

                    var decision = await _dashboardWorkflow.EvaluateRfidEventAsync(
                        cardId,
                        _getSelectedProductName(),
                        _getIsAutoMode(),
                        isScaleStable: _scaleService.IsScaleStable,
                        currentWeight: _scaleService.CurrentWeight,
                        isOnePassMode: _getIsOnePassMode());

                    if (decision.ShouldShowMessage)
                        CameraMessageRequested?.Invoke(decision.CameraMessage, decision.MessageAutoHide);

                    if (decision.ShouldStartPendingTimeout)
                        PendingTimeoutStartRequested?.Invoke();

                    if (decision.ShouldSave)
                        await (AutoSaveRequested?.Invoke(decision.WeightToSave, decision.PendingVehicle)
                               ?? Task.CompletedTask);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[COORDINATOR] Lỗi trong Dispatcher callback của RFID event.");
                }
            });
        }

        private void EmitScaleStatus(HardwareConnectionStatus newStatus, bool forceUiNotify = false)
        {
            bool changed;
            lock (_scaleStatusLock)
            {
                changed = _lastBroadcastedScaleStatus != newStatus;
                _lastBroadcastedScaleStatus = newStatus;
            }

            if (!changed && !forceUiNotify) return;

            _monitorTelemetry?.UpdateDeviceStatus("Scale", newStatus, markActivity: newStatus == HardwareConnectionStatus.Online);
            Application.Current?.Dispatcher?.BeginInvoke(() =>
                HardwareStatusChanged?.Invoke("Scale", newStatus));
        }

        private void StartHardwareWatchdog()
        {
            _hardwareWatchdog.StartHardwareWatchdog(
                _hardwareWatchdogSeconds,
                () =>
                {
                    // Mất tín hiệu dữ liệu (Im lặng):
                    // Nếu port vẫn mở thì chuyển sang màu Vàng (Connecting), không spam ForceReconnect liên tục khi chưa có gói tin
                    bool wasReceiving = _scaleDataReceived;
                    _scaleDataReceived = false;

                    if (_scaleService.IsConnected && !_scaleService.IsReconnecting)
                    {
                        var nowUtc = DateTime.UtcNow;
                        if (wasReceiving || (nowUtc - _lastSilentForceReconnectUtc).TotalSeconds >= 60)
                        {
                            _lastSilentForceReconnectUtc = nowUtc;
                            Log.Warning("[COORDINATOR] Phát hiện im lặng tín hiệu tại {Port} (wasReceiving={WasReceiving}). Yêu cầu tái kết nối chủ động...", _scaleService.PortName, wasReceiving);
                            _scaleService.ForceReconnect();
                        }
                    }

                    var status = _scaleService.IsConnected
                        ? HardwareConnectionStatus.Connecting
                        : HardwareConnectionStatus.Offline;
                    EmitScaleStatus(status);
                });
        }

        // =========================================================================
        // HARDWARE CONNECTION STATUS HANDLERS
        // =========================================================================

        /// <summary>
        /// Yêu cầu làm mới trạng thái hiển thị của phần cứng và đèn UHF trên UI thread.
        /// Được DashboardViewModel gọi ngay sau khi khởi động và đăng ký lắng nghe sự kiện.
        /// </summary>
        public void RequestHardwareStatusRefresh()
        {
            Application.Current?.Dispatcher?.InvokeAsync(() =>
            {
                RefreshInitialHardwareStatus();
            });
        }

        /// <summary>
        /// Đọc trạng thái thực của hardware ngay sau khi Subscribe events (giải quyết race condition
        /// khởi động). Chỉ set dot màu — không trigger toast hay camera message.
        /// </summary>
        private void RefreshInitialHardwareStatus()
        {
            // Scale: Nếu port mở được thì 'Connecting' (vàng) — chưa có dữ liệu nên chưa thể xác nhận Online
            // Port mở không đảm bảo cáp được cắm vào thiết bị thực tế
            HardwareConnectionStatus scaleStatus;
            if (_scaleService.IsDisabled)
                scaleStatus = HardwareConnectionStatus.Disabled;
            else if (_scaleDataReceived)
                scaleStatus = HardwareConnectionStatus.Online;
            else
                scaleStatus = _scaleService.IsConnected ? HardwareConnectionStatus.Connecting : HardwareConnectionStatus.Offline;

            EmitScaleStatus(scaleStatus, forceUiNotify: true);

            // RFID: 'Online' (xanh) cho các reader có port đang mở sẵn sàng quét
            var connectedRoles = _rfidService.ConnectedReaderRoles;
            
            foreach (var role in new[] { ReaderRoles.ScaleIn, ReaderRoles.ScaleOut, ReaderRoles.Desk })
            {
                string port = _configuration[$"RfidSettings:{role}:ComPort"];
                HardwareConnectionStatus status;

                if (port == "None")
                {
                    status = HardwareConnectionStatus.Disabled;
                }
                else
                {
                    status = connectedRoles.Contains(role)
                        ? HardwareConnectionStatus.Online     // Đã kết nối thành công, sẵn sàng hoạt động (Green)
                        : HardwareConnectionStatus.Offline;    // Port không mở / Không kết nối được (Red)
                }
                HardwareStatusChanged?.Invoke(role, status);
                _monitorTelemetry?.UpdateDeviceStatus(role, status);
            }

            // Đồng bộ trạng thái phát sóng UHF thực tế của các anten tự động (Blink/Tắt)
            RfidScanningStateChanged?.Invoke(_rfidService.IsAutoReadersActive);
        }


        /// <summary>Phản ứng khi đầu cân mất kết nối: reset form và hiển thị cảnh báo.</summary>
        private void OnScaleDisconnected()
        {
            _scaleDataReceived = false; // reset để lần kết nối lại phải nhận data mới được set Online
            _dashboardWorkflow.ClearPendingData();
            EmitScaleStatus(HardwareConnectionStatus.Offline);
            Application.Current?.Dispatcher?.InvokeAsync(() =>
            {
                FormResetRequested?.Invoke(string.Empty);
            });
        }

        /// <summary>Phản ứng khi đầu cân kết nối lại thành công.</summary>
        private void OnScaleReconnected()
        {
            // Kết nối lại thành công — reset cờ, đợi dữ liệu thực tế mới set Online
            // (OnScaleWeightChanged sẽ set Online khi frame đầu tiên đến)
            _scaleDataReceived = false;
            EmitScaleStatus(HardwareConnectionStatus.Connecting);
        }

        /// <summary>Hiển thị thông tin lần thử kết nối lại đang diễn ra.</summary>
        private void OnScaleReconnectAttempting(int attempt)
        {
            // Reset cờ khi đang thử lại
            _scaleDataReceived = false;
            EmitScaleStatus(HardwareConnectionStatus.Reconnecting);
        }

        /// <summary>Phản ứng khi một đầu đọc RFID mất kết nối.</summary>
        private void OnRfidReaderDisconnected(string roleName)
        {
            _monitorTelemetry?.UpdateDeviceStatus(roleName, HardwareConnectionStatus.Offline);
            Application.Current?.Dispatcher?.InvokeAsync(() =>
            {
                HardwareStatusChanged?.Invoke(roleName, HardwareConnectionStatus.Offline);
            });
        }

        /// <summary>Phản ứng khi một đầu đọc RFID kết nối lại thành công.</summary>
        private void OnRfidReaderReconnected(string roleName)
        {
            _monitorTelemetry?.UpdateDeviceStatus(roleName, HardwareConnectionStatus.Online, markActivity: true);
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                HardwareStatusChanged?.Invoke(roleName, HardwareConnectionStatus.Online);
            });
        }

        /// <summary>Phản ứng khi trạng thái cổng tiếp nhận thẻ tự động thay đổi (đồng bộ đèn UHF).</summary>
        private void OnAutoReadersStateChanged(bool isActive)
        {
            Application.Current?.Dispatcher?.BeginInvoke(() =>
                RfidScanningStateChanged?.Invoke(isActive));
        }

        /// <summary>Phản ứng khi trạng thái phần cứng đèn tín hiệu thay đổi.</summary>
        private void OnSignalLightHardwareStatusChanged(HardwareConnectionStatus status)
        {
            Application.Current?.Dispatcher?.BeginInvoke(() =>
                HardwareStatusChanged?.Invoke("SignalLight", status));
        }

        // =========================================================================
        // CLEANUP
        // =========================================================================
        public void Dispose()
        {
            _scaleService.WeightChanged         -= OnScaleWeightChanged;
            _scaleService.Disconnected           -= OnScaleDisconnected;
            _scaleService.Reconnected            -= OnScaleReconnected;
            _scaleService.ReconnectAttempting    -= OnScaleReconnectAttempting;
            _rfidService.CardRead                -= OnRfidCardRead;
            _rfidService.ReaderDisconnected      -= OnRfidReaderDisconnected;
            _rfidService.ReaderReconnected       -= OnRfidReaderReconnected;
            _rfidService.AutoReadersStateChanged -= OnAutoReadersStateChanged;
            _signalLightService.HardwareStatusChanged -= OnSignalLightHardwareStatusChanged;
            _hardwareWatchdog.StopAll();
            Log.Information("[COORDINATOR] Coordinator đã dừng và giải phóng resources.");
        }
    }
}
