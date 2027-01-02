using System;
using System.Threading;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Models;
using AutoWeighbridgeSystem.Common;
using Serilog;
using Microsoft.Extensions.Configuration;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Dịch vụ chạy ngầm cấp hệ thống để xử lý các tác vụ Tự động hóa (True Auto).
    /// Đảm bảo việc Cân xe và Đăng ký xe tự động diễn ra 24/7 bất kể View nào đang hiển thị.
    /// </summary>
    public sealed class BackgroundAutomationService : IDisposable
    {
        private readonly DashboardEventCoordinator _coordinator;
        private readonly DashboardSaveService _saveService;
        private readonly RfidMultiService _rfidService;
        private readonly RfidBusinessService _rfidBusiness;
        private readonly ScaleService _scaleService;
        private readonly IConfiguration _configuration;
        private readonly IUserNotificationService _notificationService;
        private readonly AlarmService _alarmService;
        private readonly ViewTrackerService _viewTracker;
        private readonly SignalLightService _signalLightService;
        private readonly SilentFaultDetector? _faultDetector;

        private readonly decimal _minWeightThreshold;
        private readonly int _registrationQueueTimeoutSeconds;

        // Quản lý hàng chờ đăng ký/cập nhật bì tự động
        private readonly object _tareLock = new();
        private readonly SemaphoreSlim _autoSaveLock = new(1, 1);
        private PendingTareVehicleData? _pendingTareVehicle;
        private CancellationTokenSource? _tareTimeoutCts;
        private bool _wasScaleOccupiedForTare = false;

        /// <summary>
        /// [PLAN-341] Trạng thái Auto Mode thực tế của màn hình Đăng ký xe (đồng bộ hai chiều với UI).
        /// </summary>
        public bool IsRegistrationAutoMode { get; set; }

        /// <summary>Sự kiện báo cho các UI biết cần làm mới danh sách dữ liệu. Truyền kèm thông điệp hiển thị và đối tượng vé cân nếu có.</summary>
        public event Action<string, WeighingTicket?>? DataChanged;

        public BackgroundAutomationService(
            DashboardEventCoordinator coordinator,
            DashboardSaveService saveService,
            RfidMultiService rfidService,
            RfidBusinessService rfidBusiness,
            ScaleService scaleService,
            IConfiguration configuration,
            IUserNotificationService notificationService,
            AlarmService alarmService,
            ViewTrackerService viewTracker,
            SignalLightService signalLightService,
            SilentFaultDetector? faultDetector = null)
        {
            _coordinator = coordinator;
            _saveService = saveService;
            _rfidService = rfidService;
            _rfidBusiness = rfidBusiness;
            _scaleService = scaleService;
            _configuration = configuration;
            _notificationService = notificationService;
            _alarmService = alarmService;
            _viewTracker = viewTracker;
            _signalLightService = signalLightService;
            _faultDetector = faultDetector;

            // Khởi tạo các kết nối COM của đèn ngầm từ lúc bật app để phản hồi tức thời
            _signalLightService.Initialize();

            _minWeightThreshold = decimal.TryParse(
                configuration["ScaleSettings:MinWeightThreshold"], out decimal mt) ? mt : 200;

            _registrationQueueTimeoutSeconds = int.TryParse(
                configuration["ScaleSettings:RegistrationQueueTimeoutSeconds"], out int rqts) ? rqts : 30;

            IsRegistrationAutoMode = bool.TryParse(
                configuration["ScaleSettings:RegistrationDefaultAutoMode"], out bool ram) ? ram : true;

            // 1. Đăng ký lắng nghe Cân tự động
            _coordinator.AutoSaveRequested += OnAutoSaveRequested;

            // 2. Đăng ký lắng nghe Đăng ký xe tự động (tại bàn)
            _rfidService.CardRead += OnRfidCardReadAtDesk;

            // 3. Theo dõi trọng lượng cân cho hàng chờ cập nhật bì tự động (KHÔNG tắt/bật đầu đọc Desk — PLAN-341)
            _scaleService.WeightChanged += OnScaleWeightChangedForDeskControl;

            // Đảm bảo đầu đọc Desk luôn Always-Ready ngay từ lúc khởi động
            _rfidService.SetDeskReaderActive(true);

            Log.Information("[AUTOMATION] Background Automation Service đã khởi động.");
        }

        // =========================================================================
        // XỬ LÝ CÂN TỰ ĐỘNG (DASHBOARD AUTO)
        // =========================================================================
        private async Task OnAutoSaveRequested(decimal weight, PendingVehicleData pendingData)
        {
            // [PLAN-339] Khóa tuần tự chống lưu song song khi 2 sự kiện RFID/Scale bắn sát nhau
            await _autoSaveLock.WaitAsync();
            try
            {
                Log.Information("[AUTOMATION] Nhận yêu cầu Lưu phiếu tự động cho xe: {Plate}", pendingData.LicensePlate);

                var request = new DashboardSaveRequest(
                    LicensePlate: pendingData.LicensePlate ?? string.Empty,
                    CustomerName: pendingData.CustomerName ?? "Khách lẻ",
                    ProductName: pendingData.ProductName ?? "Hàng hóa",
                    FinalWeight: weight,
                    IsOnePassMode: pendingData.IsOnePassMode,
                    VehicleId: pendingData.VehicleId
                );

                var result = await _saveService.ExecuteSaveAsync(request);

                if (result.IsSuccess)
                {
                    Log.Information("[AUTOMATION] Đã lưu phiếu tự động thành công: {Plate}", pendingData.LicensePlate);

                    // Đánh thức RFID và ghi nhận lưu thành công để phục vụ cân nối đuôi
                    _coordinator.MarkAsSaved(pendingData.RfidTagId, result.FinalWeight);
                    _faultDetector?.NotifySaveSuccess();

                    // CHỈ HIỆN TOAST NẾU NGƯỜI DÙNG ĐANG KHÔNG Ở TAB DASHBOARD
                    if (_viewTracker.CurrentView != ViewType.Dashboard)
                    {
                        _notificationService.ShowInfo($"[AUTO] Đã lưu phiếu cân cho xe {pendingData.LicensePlate}: {result.FinalWeight:N0} kg");
                    }

                    // Thông báo cho UI làm mới danh sách (vẫn làm mới kể cả đang ở tab đó để nhảy số)
                    DataChanged?.Invoke(UiText.Messages.AutoSaveSuccessOverlay(pendingData.LicensePlate ?? string.Empty, result.FinalWeight, result.Message), result.Ticket);
                }
                else
                {
                    // [PLAN-342] Giải phóng khóa tạm thời để xe trên cân có thể quẹt lại nếu lưu thất bại
                    _coordinator.CancelInFlightSaveLock(pendingData.RfidTagId);

                    // [PLAN-339] Báo lỗi rõ ràng lên thanh OSD vàng 1 dòng để người vận hành biết nguyên nhân ngay lập tức
                    string reason = result.HasException
                        ? "Lỗi hệ thống khi lưu phiếu tự động."
                        : (result.Message ?? "Không thể lưu phiếu.");

                    Log.Warning("[AUTOMATION] Lưu phiếu tự động thất bại ({Plate}): {Message}", pendingData.LicensePlate, reason);
                    _coordinator.NotifyCameraMessage($"⚠️ {pendingData.LicensePlate}: {reason}", autoHide: true);
                    if (_faultDetector != null)
                        _ = _faultDetector.ReportSaveFailureAsync(pendingData.LicensePlate, reason);

                    if (_viewTracker.CurrentView != ViewType.Dashboard)
                    {
                        _notificationService.ShowWarning($"[AUTO] {pendingData.LicensePlate}: {reason}");
                    }
                }
            }
            finally
            {
                _autoSaveLock.Release();
            }
        }

        // =========================================================================
        // XỬ LÝ ĐĂNG KÝ TỰ ĐỘNG (REGISTRATION AUTO)
        // =========================================================================
        private void OnRfidCardReadAtDesk(string readerRole, string cardId)
        {
            // Chỉ xử lý đầu đọc tại bàn (Desk) cho mục đích cập nhật bì tự động ngầm
            if (readerRole != ReaderRoles.Desk) return;

            // [PLAN-341] Kiểm tra trạng thái Auto Mode thực tế đã đồng bộ với UI
            if (!IsRegistrationAutoMode) return;

            // [PLAN-341] Nếu người dùng đang mở tab Đăng ký xe -> nhường hoàn toàn cho VehicleRegistrationViewModel xử lý
            // để đảm bảo chỉ chạy duy nhất 1 nơi (hết trùng 2 lần lưu DB & hú còi).
            if (_viewTracker.CurrentView == ViewType.VehicleRegistration) return;

            // [PLAN-341] Chỉ kích hoạt tự động cập nhật bì ngầm khi thực sự có xe trên bàn cân (>= MinWeightThreshold)
            if (_scaleService.CurrentWeight < _minWeightThreshold) return;

            // Chạy trong Task để tránh block luồng nhận RFID
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await _rfidBusiness.ProcessRawCardAsync(cardId);

                    // Chỉ xử lý xe ĐÃ ĐĂNG KÝ thẻ (Cập nhật bì tự động)
                    if (result.IsSuccess && result.ExistingVehicle != null)
                    {
                        lock (_tareLock)
                        {
                            if (_pendingTareVehicle != null)
                            {
                                Log.Information("[AUTOMATION] Đã có xe {Plate} trong hàng chờ cập nhật bì. Bỏ qua thẻ mới: {NewPlate}.",
                                    _pendingTareVehicle.LicensePlate, result.ExistingVehicle.LicensePlate);
                                return;
                            }

                            _pendingTareVehicle = new PendingTareVehicleData(
                                result.ExistingVehicle.VehicleId,
                                result.ExistingVehicle.LicensePlate,
                                DateTime.Now
                            );

                            _wasScaleOccupiedForTare = _scaleService.CurrentWeight >= _minWeightThreshold;

                            // Hủy timeout cũ nếu có và bắt đầu timeout mới
                            _tareTimeoutCts?.Cancel();
                            _tareTimeoutCts = new CancellationTokenSource();
                            StartTareTimeout(_tareTimeoutCts.Token);
                        }

                        Log.Information("[AUTOMATION] Đã nhận thẻ đăng ký bì cho xe: {Plate}. Chờ cân ổn định...", result.ExistingVehicle.LicensePlate);
                        DataChanged?.Invoke($"⏳ ĐÃ NHẬN THẺ ĐĂNG KÝ BÌ\nXe: {result.ExistingVehicle.LicensePlate}\nVui lòng di chuyển xe lên cân.", null);

                        // Kích hoạt đèn tín hiệu ngầm (chạy luồng riêng ThreadPool, không ảnh hưởng đến phần mềm)
                        _ = Task.Run(() => _signalLightService.TriggerLightAsync());

                        // Kiểm tra ngay lập tức nếu cân hiện tại đã ổn định sẵn
                        CheckPendingTareUpdate(_scaleService.CurrentWeight, _scaleService.IsScaleStable);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[AUTOMATION] Lỗi xử lý đăng ký xe tự động ngầm khi nhận thẻ");
                }
            });
        }

        // =========================================================================
        // ĐIỀU KHIỂN DESK READER THỨC/NGỦ (AUTO MODE) & XỬ LÝ HÀNG CHỜ BÌ
        // =========================================================================

        /// <summary>
        /// [PLAN-341] Theo dõi trọng lượng cân để chốt hàng chờ cập nhật bì tự động (nếu có).
        /// Tuyệt đối KHÔNG tắt/bật đầu đọc Desk theo tải trọng — Desk luôn Always-Ready để quẹt đăng ký mọi lúc.
        /// </summary>
        private void OnScaleWeightChangedForDeskControl(decimal weight, bool isStable)
        {
            if (!IsRegistrationAutoMode) return;

            // Kiểm tra và xử lý hàng chờ cập nhật bì khi cân nặng hoặc trạng thái ổn định thay đổi
            CheckPendingTareUpdate(weight, isStable);
        }

        private void CheckPendingTareUpdate(decimal weight, bool isStable)
        {
            PendingTareVehicleData? targetVehicle = null;
            lock (_tareLock)
            {
                if (_pendingTareVehicle == null) return;

                bool vehicleOnScale = weight >= _minWeightThreshold;

                // Nếu xe đã từng lên cân, giờ đi xuống cân dưới ngưỡng trước khi ổn định -> Hủy lệnh chờ
                if (_wasScaleOccupiedForTare && !vehicleOnScale)
                {
                    targetVehicle = _pendingTareVehicle;
                    Log.Information("[AUTOMATION] Xe {Plate} đã xuống cân trước khi cập nhật bì. Hủy hàng chờ.", targetVehicle.LicensePlate);
                    ResetTareQueue();
                    
                    // Phát thông báo hủy ra ngoài UI
                    DataChanged?.Invoke($"❌ HỦY CẬP NHẬT BÌ\nXe {targetVehicle.LicensePlate} đã xuống cân.", null);
                    return;
                }

                if (vehicleOnScale)
                {
                    _wasScaleOccupiedForTare = true;
                }

                // Nếu cân ổn định và có xe trên cân -> Lưu
                if (isStable && vehicleOnScale)
                {
                    targetVehicle = _pendingTareVehicle;
                    ResetTareQueue(); // Xóa hàng chờ ngay để tránh xử lý trùng lặp
                }
            }

            if (targetVehicle != null)
            {
                // Tiến hành lưu vào cơ sở dữ liệu bất đồng bộ
                _ = Task.Run(async () =>
                {
                    try
                    {
                        Log.Information("[AUTOMATION] Thực hiện cập nhật bì tự động cho xe: {Plate}, Trọng lượng: {Weight}",
                            targetVehicle.LicensePlate, weight);

                        var success = await _rfidBusiness.UpdateVehicleTareWeightAsync(targetVehicle.VehicleId, weight);

                        if (success)
                        {
                            _ = _alarmService.TriggerAlarmAsync();

                            if (_viewTracker.CurrentView != ViewType.VehicleRegistration)
                            {
                                _notificationService.ShowInfo($"[AUTO] Đã cập nhật bì tự động cho xe {targetVehicle.LicensePlate}: {weight:N0} kg");
                            }

                            DataChanged?.Invoke($"✔️ ĐÃ CẬP NHẬT BÌ TỰ ĐỘNG\n{targetVehicle.LicensePlate} ({weight:N0} kg)", null);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "[AUTOMATION] Lỗi xử lý cập nhật bì tự động từ hàng chờ");
                    }
                });
            }
        }

        private void StartTareTimeout(CancellationToken token)
        {
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(_registrationQueueTimeoutSeconds), token);

                    if (token.IsCancellationRequested) return;

                    string? plate = null;
                    lock (_tareLock)
                    {
                        if (_pendingTareVehicle != null)
                        {
                            plate = _pendingTareVehicle.LicensePlate;
                            ResetTareQueue();
                        }
                    }

                    if (plate != null)
                    {
                        Log.Information("[AUTOMATION] Hết thời gian chờ xe {Plate} lên cân để cập nhật bì. Xóa hàng chờ.", plate);
                        DataChanged?.Invoke($"❌ HẾT THỜI GIAN CHỜ BÌ\nXe {plate} không lên cân.", null);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Hủy bình thường do cập nhật bì thành công hoặc xe xuống cân
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[AUTOMATION] Lỗi trong luồng đếm ngược timeout hàng chờ bì");
                }
            }, token);
        }

        private void ResetTareQueue()
        {
            _pendingTareVehicle = null;
            _wasScaleOccupiedForTare = false;
            _tareTimeoutCts?.Cancel();
            _tareTimeoutCts = null;
        }

        public void Dispose()
        {
            _coordinator.AutoSaveRequested -= OnAutoSaveRequested;
            _rfidService.CardRead -= OnRfidCardReadAtDesk;
            _scaleService.WeightChanged -= OnScaleWeightChangedForDeskControl;

            lock (_tareLock)
            {
                _tareTimeoutCts?.Cancel();
                _tareTimeoutCts?.Dispose();
            }

            _autoSaveLock.Dispose();
            Log.Information("[AUTOMATION] Background Automation Service đã dừng.");
        }
    }

    /// <summary>Dữ liệu xe đang chờ cập nhật bì.</summary>
    public sealed record PendingTareVehicleData(int VehicleId, string LicensePlate, DateTime CreatedTime);
}
