using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AutoWeighbridgeSystem.Common;
using AutoWeighbridgeSystem.Models;
using AutoWeighbridgeSystem.Services;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AutoWeighbridgeSystem.ViewModels
{
    public partial class DashboardViewModel : ObservableObject, IDisposable
    {
        // =========================================================================
        // DEPENDENCIES
        // =========================================================================
        private readonly IConfiguration _configuration;
        private readonly ScaleService _scaleService;
        private readonly DashboardEventCoordinator _coordinator;
        private readonly DashboardSaveService _dashboardSaveService;
        private readonly DashboardDataService _dashboardDataService;
        private readonly WeighingBusinessService _weighingBusiness;
        private readonly IUserNotificationService _notificationService;
        private readonly AlarmService _alarmService;
        private readonly SignalLightService _signalLightService;
        private readonly AppSession _appSession;
        private readonly BackgroundAutomationService _automationService;
        private readonly CameraService _cameraService;
        
        public SystemClockService Clock { get; }
        private readonly Func<string, QuickVehicleRegisterViewModel> _quickRegisterVmFactory;

        // =========================================================================
        // TRẠNG THÁI NỘI BỘ
        // =========================================================================
        private readonly SemaphoreSlim _saveLock = new SemaphoreSlim(1, 1);
        private readonly Action _updateWeightDisplayAction;
        private readonly System.Threading.Timer? _calibrationTimer;
        private decimal _pendingDisplayWeight;
        private volatile bool _pendingDisplayStable;
        private TaskCompletionSource<bool> _quickRegisterTcs;

        // =========================================================================
        // OBSERVABLE PROPERTIES
        // =========================================================================
        [ObservableProperty] private string _weightDisplay = "0";
        [ObservableProperty] private bool _isScaleStable = false;
        [ObservableProperty] private decimal _lockedWeight = 0;
        [ObservableProperty] private string _stationName = "KHOÁNG SẢN RẠNG ĐÔNG - ĐIỀU HÀNH TRẠM CÂN";

        private volatile bool _isWeightLockedVolatile = false;
        public bool IsWeightLocked
        {
            get => _isWeightLockedVolatile;
            set { if (SetProperty(ref _isWeightLockedVolatile, value)) OnPropertyChanged(nameof(IsManualMode)); }
        }

        [ObservableProperty] private string _licensePlate = "";
        [ObservableProperty] private string _customerName = "";
        [ObservableProperty] private string _productName = "";
        [ObservableProperty] private string _rfidInput = "";
        [ObservableProperty] private string _rfidLocationLabel = "Mã thẻ RFID (Đang chờ...):";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanManualSave))]
        [NotifyPropertyChangedFor(nameof(IsManualMode))]
        private bool _isAutoMode = true;
        [ObservableProperty] private bool _isOnePassMode = false;

        [ObservableProperty] private string _cameraStatus = "Camera Online";
        [ObservableProperty] private string _cameraMessage = "";
        [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanManualSave))] private bool _isSaving = false;

        [ObservableProperty] private bool _isRfidScanning = false;

        public HardwareStatusMonitor HardwareStatus { get; } = new();

        [ObservableProperty] private ObservableCollection<WeighingTicket> _recentTickets = new();
        [ObservableProperty] private WeighingTicket _selectedRecentTicket;
        [ObservableProperty] private int _todayTicketCount;
        [ObservableProperty] private QuickVehicleRegisterViewModel _quickRegisterVm;

        public AutocompleteProvider<string> VehicleAutocomplete { get; } = new(Array.Empty<string>(), (item, text) => item.Contains(text, StringComparison.OrdinalIgnoreCase));
        public AutocompleteProvider<string> CustomerAutocomplete { get; } = new(Array.Empty<string>(), (item, text) => item.Contains(text, StringComparison.OrdinalIgnoreCase));
        public AutocompleteProvider<string> ProductAutocomplete { get; } = new(Array.Empty<string>(), (item, text) => item.Contains(text, StringComparison.OrdinalIgnoreCase));

        public bool IsManualMode => !IsAutoMode;
        public bool CanManualSave => !IsAutoMode && !IsSaving;

        // =========================================================================
        // CONSTRUCTOR
        // =========================================================================
        public DashboardViewModel(
            IConfiguration configuration,
            ScaleService scaleService,
            DashboardEventCoordinator coordinator,
            DashboardSaveService dashboardSaveService,
            DashboardDataService dashboardDataService,
            WeighingBusinessService weighingBusiness,
            IUserNotificationService notificationService,
            AlarmService alarmService,
            SignalLightService signalLightService,
            AppSession appSession,
            SystemClockService clock,
            BackgroundAutomationService automationService,
            CameraService cameraService,
            Func<string, QuickVehicleRegisterViewModel> quickRegisterVmFactory)
        {
            _configuration = configuration;
            _scaleService = scaleService;
            _coordinator = coordinator;
            _dashboardSaveService = dashboardSaveService;
            _dashboardDataService = dashboardDataService;
            _weighingBusiness = weighingBusiness;
            _notificationService = notificationService;
            _alarmService = alarmService;
            _signalLightService = signalLightService;
            _appSession = appSession;
            Clock = clock;
            _automationService = automationService;
            _cameraService = cameraService;
            _quickRegisterVmFactory = quickRegisterVmFactory;

            _updateWeightDisplayAction = () => {
                WeightDisplay = _pendingDisplayWeight.ToString("N0");
                IsScaleStable = _pendingDisplayStable;
            };

            LoadUiConfiguration();
            InitializeCamera();

            // Subscribe camera events tập trung tại ViewModel
            _cameraService.HardwareStatusChanged += OnCameraHardwareStatusChanged;
            _cameraService.Reconnecting += OnCameraReconnecting;
            _cameraService.Reconnected += OnCameraReconnected;

            _scaleService.WeightChanged += OnScaleWeightChangedUiUpdate;
            
            // Subscribe events từ Coordinator
            _coordinator.FormResetRequested += OnFormResetRequested;
            _coordinator.CameraMessageRequested += OnCameraMessageRequested;
            _coordinator.RfidCaptured += OnRfidCaptured;
            _coordinator.PendingTimeoutStartRequested += OnPendingTimeoutStartRequested;
            _coordinator.HardwareStatusChanged += OnHardwareStatusChanged;
            _coordinator.RfidScanningStateChanged += OnRfidScanningStateChanged;
            _alarmService.HardwareStatusChanged += OnAlarmHardwareStatusChanged;

            // Lắng nghe tín hiệu khi Service ngầm lưu xong dữ liệu
            _automationService.DataChanged += OnBackgroundDataChanged;

            // Coordinator đã được khởi động từ App.xaml.cs với defaults.
            // Chỉ cần cập nhật Func delegates để Coordinator dùng state thực tế từ UI.
            _coordinator.UpdateStateDelegates(
                getIsAutoMode:          () => IsAutoMode,
                getIsWeightLocked:      () => IsWeightLocked,
                getIsProcessingSave:    () => _saveLock.CurrentCount == 0,
                getSelectedProductName: () => !string.IsNullOrEmpty(ProductName) ? ProductName : "Hàng hóa",
                getIsOnePassMode:       () => IsOnePassMode);

            // Làm mới hiển thị trạng thái phần cứng và đèn UHF trên UI ngay khi vừa load xong
            _coordinator.RequestHardwareStatusRefresh();

            _ = LoadInitialDataAsync();
            _ = LoadRecentTicketsAsync();
            _alarmService.Initialize();
            _signalLightService.Initialize();

            // Định kỳ 10 phút hiệu chuẩn lại dữ liệu từ Database (đồng bộ lại RAM đề phòng sai lệch tích lũy)
            _calibrationTimer = new System.Threading.Timer(async _ =>
            {
                try
                {
                    await LoadRecentTicketsAsync();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Lỗi hiệu chuẩn dữ liệu định kỳ trên Dashboard");
                }
            }, null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10));
        }

        private void LoadUiConfiguration()
        {
            StationName = _configuration["GeneralSettings:StationName"] ?? "KHOÁNG SẢN RẠNG ĐÔNG - ĐIỀU HÀNH TRẠM CÂN";
            if (bool.TryParse(_configuration["ScaleSettings:DefaultToAutoMode"], out bool isAuto)) IsAutoMode = isAuto;
            if (bool.TryParse(_configuration["ScaleSettings:DefaultToOnePassMode"], out bool isOnePass)) IsOnePassMode = isOnePass;
        }

        private void InitializeCamera()
        {
            _cameraService.Initialize();
        }

        // =========================================================================
        // CAMERA EVENT HANDLERS (Hikvision Native SDK Live View)
        // =========================================================================

        /// <summary>
        /// Gọi từ code-behind View khi PictureBox HWND đã sẵn sàng.
        /// </summary>
        public void StartCameraStream(IntPtr windowHandle)
        {
            _ = Task.Run(async () =>
            {
                await _cameraService.StartRealPlayAsync(windowHandle);
            });
        }

        public void StopCameraStream()
        {
            _ = _cameraService.StopRealPlayAsync();
        }

        private void OnCameraHardwareStatusChanged(HardwareConnectionStatus status)
        {
            Application.Current?.Dispatcher?.InvokeAsync(() =>
            {
                NotifyCameraStatus(status);
                CameraStatus = status switch
                {
                    HardwareConnectionStatus.Online => "Camera Online (Hikvision SDK)",
                    HardwareConnectionStatus.Connecting => "🔄 ĐANG KẾT NỐI CAMERA...",
                    HardwareConnectionStatus.Disabled => "Camera bị vô hiệu hóa",
                    _ => "⚠️ MẤT KẾT NỐI CAMERA"
                };
            });
        }

        private void OnCameraReconnecting(object? sender, EventArgs e)
        {
            Application.Current?.Dispatcher?.InvokeAsync(() =>
            {
                CameraStatus = "🔄 ĐANG KẾT NỐI LẠI CAMERA...";
                NotifyCameraStatus(HardwareConnectionStatus.Connecting);
            });
        }

        private void OnCameraReconnected(object? sender, EventArgs e)
        {
            Application.Current?.Dispatcher?.InvokeAsync(() =>
            {
                CameraStatus = "Camera Online (Hikvision SDK)";
                NotifyCameraStatus(HardwareConnectionStatus.Online);
            });
        }

        private void OnScaleWeightChangedUiUpdate(decimal weight, bool isStable)
        {
            if (IsWeightLocked) return;
            _pendingDisplayWeight = weight;
            _pendingDisplayStable = isStable;
            // Dùng DispatcherPriority.Render để vẽ số cân ngay lập tức cùng nhịp GPU/Màn hình,
            // không bị hoãn lại sau các tác vụ render của Camera Hikvision Live View.
            Application.Current?.Dispatcher.BeginInvoke(_updateWeightDisplayAction, DispatcherPriority.Render);
        }

        private void OnBackgroundDataChanged(string successMessage, WeighingTicket? ticket)
        {
            Application.Current?.Dispatcher.InvokeAsync(async () => {
                await ShowSuccessAndResetFormAsync(successMessage, ticket);
            });
        }

        private DateTime _lastRfidScanningStart = DateTime.MinValue;
        private System.Threading.Timer? _rfidScanningDelayTimer;

        partial void OnIsRfidScanningChanged(bool value)
        {
            Log.Information("[UHF-DEBUG] Property IsRfidScanning thực tế trên VM đã đổi thành: {Value}", value);
        }

        private void OnRfidScanningStateChanged(bool isScanning)
        {
            Log.Information("[UHF-DEBUG] Nhận sự kiện OnRfidScanningStateChanged từ Coordinator: {IsScanning}", isScanning);
            if (isScanning)
            {
                _lastRfidScanningStart = DateTime.Now;
                _rfidScanningDelayTimer?.Dispose();
                _rfidScanningDelayTimer = null;
                IsRfidScanning = true;
                Log.Information("[UHF-DEBUG] BẬT ĐÈN UHF (IsRfidScanning = true)");
            }
            else
            {
                var elapsedMs = (DateTime.Now - _lastRfidScanningStart).TotalMilliseconds;
                const double minDurationMs = 1500; // Giữ đèn sáng tối thiểu 1.5 giây để mắt người kịp nhìn thấy

                Log.Information("[UHF-DEBUG] Yêu cầu TẮT ĐÈN UHF. Thời gian anten đã phát sóng: {ElapsedMs:F1}ms", elapsedMs);
                if (elapsedMs < minDurationMs)
                {
                    var delayMs = (int)(minDurationMs - elapsedMs);
                    Log.Information("[UHF-DEBUG] Sóng tắt quá nhanh ({Elapsed:F1}ms < 1500ms) -> Kích hoạt Timer hoãn tắt thêm {DelayMs}ms", elapsedMs, delayMs);
                    _rfidScanningDelayTimer?.Dispose();
                    _rfidScanningDelayTimer = new System.Threading.Timer(_ =>
                    {
                        Application.Current?.Dispatcher?.InvokeAsync(() =>
                        {
                            Log.Information("[UHF-DEBUG] Timer kết thúc hoãn 1.5s -> Thực hiện TẮT ĐÈN UHF");
                            IsRfidScanning = false;
                        });
                    }, null, delayMs, System.Threading.Timeout.Infinite);
                }
                else
                {
                    Log.Information("[UHF-DEBUG] Đã phát sóng đủ {Elapsed:F1}ms >= 1500ms -> TẮT ĐÈN UHF ngay lập tức", elapsedMs);
                    IsRfidScanning = false;
                }
            }
        }

        private async Task ShowSuccessAndResetFormAsync(string successMessage, WeighingTicket? ticket = null)
        {
            // [PLAN-339] Triệt tiêu Race Condition cân nối đuôi:
            // 1. Hiện thông báo chốt cân 1 dòng với autoHide = true (tự ẩn sau 4s, hoặc tự nhường chỗ ngay nếu xe B quẹt thẻ)
            if (!string.IsNullOrEmpty(successMessage))
            {
                ShowCameraMessage(successMessage, autoHide: true);
            }
            
            // 2. Cập nhật bảng lịch sử phiếu tức thì
            if (ticket != null)
            {
                UpdateRecentTicketsLocally(ticket);
            }
            else
            {
                await LoadRecentTicketsAsync();
            }
            
            // 3. Dọn dẹp các ô nhập liệu ngay lập tức nếu chưa có xe nối đuôi mới trong hàng chờ
            // Tuyệt đối KHÔNG delay 2s rồi gọi ClearPendingData() tránh xóa nhầm xe B vừa quẹt thẻ!
            ClearFormInputsOnly();
        }

        private void UpdateRecentTicketsLocally(WeighingTicket ticket)
        {
            Application.Current?.Dispatcher?.Invoke(() => {
                var existing = RecentTickets.FirstOrDefault(t => t.TicketID == ticket.TicketID);
                if (existing != null)
                {
                    // Lần 2 (Cân ra / Hoàn thành): cập nhật phần tử trong collection để WPF render lại hàng đó
                    int index = RecentTickets.IndexOf(existing);
                    if (index >= 0)
                    {
                        RecentTickets[index] = ticket;
                    }
                }
                else
                {
                    // Lần 1 (Cân vào / Tạo mới): chèn lên đầu và giới hạn 20 phần tử hiển thị
                    RecentTickets.Insert(0, ticket);
                    if (RecentTickets.Count > 20)
                    {
                        RecentTickets.RemoveAt(RecentTickets.Count - 1);
                    }
                    TodayTicketCount++;
                }
            });
        }

        private void OnFormResetRequested(string message) { ResetForm(); ShowCameraMessage(message); }
        private void OnCameraMessageRequested(string message, bool autoHide) => ShowCameraMessage(message, autoHide);
        private void OnRfidCaptured(string cardId, string locationLabel) { RfidInput = cardId; RfidLocationLabel = locationLabel; }
        private void OnPendingTimeoutStartRequested() => _coordinator.RequestPendingTimeout();
        private void OnHardwareStatusChanged(string device, HardwareConnectionStatus status)
        {
            HardwareStatus.UpdateStatus(device, status);
            if (device == "Scale" && (status == HardwareConnectionStatus.Offline || status == HardwareConnectionStatus.Reconnecting))
            {
                IsScaleStable = false; // Khi đầu cân mất kết nối, lập tức chuyển đèn ổn định sang Đỏ
            }
        }
        private void OnAlarmHardwareStatusChanged(HardwareConnectionStatus status) => HardwareStatus.UpdateStatus("Alarm", status);
        public void NotifyCameraStatus(HardwareConnectionStatus status) => HardwareStatus.UpdateStatus("Camera", status);

        partial void OnIsAutoModeChanged(bool value)
        {
            if (value) { VehicleAutocomplete.ClearFilter(); CustomerAutocomplete.ClearFilter(); ProductAutocomplete.ClearFilter(); }
        }

        private async Task ProcessAndSaveWeighingAsync(decimal finalWeight)
        {
            if (!await _saveLock.WaitAsync(0)) return;
            try
            {
                IsSaving = true;
                LockedWeight = finalWeight;
                IsWeightLocked = true;
                WeightDisplay = LockedWeight.ToString("N0");

                var request = new DashboardSaveRequest(LicensePlate, CustomerName, ProductName, LockedWeight, IsOnePassMode);
                var result = await _dashboardSaveService.ExecuteSaveAsync(request);

                if (result.IsSuccess)
                {
                    // Ghi nhận trạng thái để phục vụ cân nối đuôi
                    _coordinator.MarkAsSaved(RfidInput, result.FinalWeight);
                    
                    await ShowSuccessAndResetFormAsync(UiText.Messages.AutoSaveSuccessOverlay(LicensePlate, result.FinalWeight, result.Message), result.Ticket);
                }
                else
                {
                    if (result.HasException) _notificationService.ShowError("Lỗi hệ thống không xác định.");
                    else _notificationService.ShowWarning(result.Message);
                    IsWeightLocked = false;
                }
            }
            catch (Exception ex) { IsWeightLocked = false; Log.Error(ex, "Lỗi lưu phiếu"); }
            finally 
            { 
                IsSaving = false;
                _saveLock.Release(); 
            }
        }

        [RelayCommand]
        private void ToggleWeightLock()
        {
            if (!IsWeightLocked)
            {
                if (!IsScaleStable) { _notificationService.ShowWarning(UiText.Messages.UnstableScaleWarning); return; }
                if (_scaleService.CurrentWeight < _coordinator.MinWeightThreshold) return;
                LockedWeight = _scaleService.CurrentWeight;
                IsWeightLocked = true;
                ShowCameraMessage($"🔒 ĐÃ CHỐT: {LockedWeight:N0} KG", false);
            }
            else { IsWeightLocked = false; LockedWeight = 0; }
        }

        [RelayCommand]
        private async Task ManualSaveAsync()
        {
            if (IsAutoMode) { _notificationService.ShowWarning(UiText.Messages.ManualModeDisableAuto); return; }
            if (string.IsNullOrWhiteSpace(LicensePlate)) { _notificationService.ShowWarning(UiText.Messages.EnterLicensePlate); return; }

            // Chống spam click
            if (IsSaving) return;

            try
            {
                IsSaving = true;

                // Tính năng mới: Tự động chốt khi nhấn Lưu
                if (!IsWeightLocked)
                {
                    // Chờ cân ổn định vô hạn định
                    if (!IsScaleStable)
                    {
                        ShowCameraMessage("⏳ ĐANG CHỜ CÂN ỔN ĐỊNH ĐỂ LƯU...", false);
                        while (!IsScaleStable)
                        {
                            if (IsAutoMode) return;
                            if (string.IsNullOrWhiteSpace(LicensePlate)) return; // Bị hủy bằng nút Làm mới
                            
                            // Thoát chờ nếu xe lùi ra khỏi cân
                            if (_scaleService.CurrentWeight < _coordinator.MinWeightThreshold)
                            {
                                ShowCameraMessage("⚠️ XE ĐÃ RỜI CÂN. HỦY CHỜ", true);
                                _notificationService.ShowWarning("Xe đã rời khỏi cân trước khi ổn định. Hệ thống đã hủy lệnh lưu.");
                                return;
                            }

                            await Task.Delay(200);
                        }
                    }
                    
                    if (_scaleService.CurrentWeight < _coordinator.MinWeightThreshold) 
                    {
                        _notificationService.ShowWarning($"Trọng lượng quá nhỏ (dưới mức tối thiểu {_coordinator.MinWeightThreshold} kg).");
                        ShowCameraMessage("", true);
                        return;
                    }

                    LockedWeight = _scaleService.CurrentWeight;
                    IsWeightLocked = true;
                    ShowCameraMessage($"🔒 ĐÃ CHỐT: {LockedWeight:N0} KG", false);
                }

                if (LockedWeight <= 0) { _notificationService.ShowWarning(UiText.Messages.LockWeightBeforeSave); return; }

                // Kiểm tra đăng ký xe nhanh (nếu là biển số lạ)
                if (!await EnsureVehicleRegisteredAsync(LicensePlate)) return;
                
                await ProcessAndSaveWeighingAsync(LockedWeight);
            }
            finally
            {
                IsSaving = false;
            }
        }

        /// <summary>
        /// Kiểm tra xe đã tồn tại chưa, nếu chưa thì hiển thị Popup đăng ký nhanh.
        /// Trả về true nếu xe hợp lệ để tiếp tục lưu phiếu, false nếu người dùng hủy đăng ký.
        /// </summary>
        private async Task<bool> EnsureVehicleRegisteredAsync(string licensePlate)
        {
            // 1. Nếu đã có sẵn trong danh sách Autocomplete thì hợp lệ luôn
            if (VehicleAutocomplete.Items.Any(plate => plate.Equals(licensePlate, StringComparison.OrdinalIgnoreCase)))
                return true;

            // 2. Kiểm tra trong DB (đề phòng xe vừa được tạo từ máy khác chưa kịp đồng bộ)
            var existingVehicle = await _dashboardDataService.GetVehicleByPlateAsync(licensePlate);
            if (existingVehicle != null)
            {
                await LoadInitialDataAsync();
                return true;
            }

            // 3. Xe chưa tồn tại => Khởi tạo ViewModel cho giao diện Overlay
            var vm = _quickRegisterVmFactory(licensePlate);
            
            // Thiết lập TaskCompletionSource để tạm treo tiến trình lưu
            _quickRegisterTcs = new TaskCompletionSource<bool>();
            
            // Gán hành động đóng Overlay
            vm.CloseAction = () => {
                _quickRegisterTcs.TrySetResult(vm.IsRegisteredAndSaved);
            };
            
            // Hiển thị Overlay
            QuickRegisterVm = vm;

            // Chờ người dùng nhấn LƯU hoặc HỦY trên giao diện Overlay
            bool isSaved = await _quickRegisterTcs.Task;
            
            // Ẩn Overlay
            QuickRegisterVm = null;

            if (!isSaved)
                return false;

            // Đăng ký thành công => Tải lại danh sách xe mới và cho phép tiếp tục
            await LoadInitialDataAsync();
            return true;
        }

        [RelayCommand]
        private async Task CancelTicketAsync()
        {
            if (SelectedRecentTicket == null || SelectedRecentTicket.IsVoid) return;
            if (!_notificationService.Confirm(UiText.Messages.CancelTicketConfirm, UiText.Titles.Confirm)) return;
            var (isSuccess, message) = await _weighingBusiness.VoidTicketAsync(SelectedRecentTicket.TicketID);
            if (isSuccess)
            {
                ShowCameraMessage($"ĐÃ HỦY: {message}");
                var existing = RecentTickets.FirstOrDefault(t => t.TicketID == SelectedRecentTicket.TicketID);
                if (existing != null)
                {
                    existing.IsVoid = true;
                    existing.VoidReason = "Hủy thủ công";
                    int index = RecentTickets.IndexOf(existing);
                    if (index >= 0)
                    {
                        RecentTickets[index] = existing;
                    }
                    TodayTicketCount = Math.Max(0, TodayTicketCount - 1);
                }
                else
                {
                    await LoadRecentTicketsAsync();
                }
            }
            else _notificationService.ShowWarning(message);
        }

        [RelayCommand] private async Task TriggerManualAlarmAsync() => await _alarmService.TriggerAlarmAsync();

        [RelayCommand]
        private void RefreshForm()
        {
            ResetForm();
            _coordinator.ForceResetRfidCycle();
            ShowCameraMessage("♻️ ĐÃ LÀM SẠCH BIỂU MẪU & ĐỒNG BỘ RFID");
        }

        [RelayCommand]
        private void CopyDataFromTicket()
        {
            if (IsAutoMode || SelectedRecentTicket == null) return;
            LicensePlate = SelectedRecentTicket.LicensePlate;
            CustomerName = SelectedRecentTicket.CustomerName;
            ProductName = SelectedRecentTicket.ProductName;
        }

        public async Task LoadInitialDataAsync()
        {
            var initialData = await _dashboardDataService.LoadInitialDataAsync();
            Application.Current?.Dispatcher?.Invoke(() => {
                VehicleAutocomplete.UpdateItems(initialData.Vehicles);
                CustomerAutocomplete.UpdateItems(initialData.Customers);
                ProductAutocomplete.UpdateItems(initialData.Products);
                ProductName = ProductAutocomplete.Items.FirstOrDefault(p => p.Equals(initialData.DefaultProductName, StringComparison.OrdinalIgnoreCase)) ?? initialData.DefaultProductName;
            });
        }

        public async Task LoadRecentTicketsAsync()
        {
            var tickets = await _dashboardDataService.LoadRecentTicketsAsync();
            Application.Current?.Dispatcher?.Invoke(() => {
                RecentTickets = new ObservableCollection<WeighingTicket>(tickets);
                TodayTicketCount = tickets.Count(t => !t.IsVoid);
            });
        }

        private CancellationTokenSource? _guidanceAutoHideCts;

        /// <summary>
        /// [PLAN-339] Dọn dẹp các ô hiển thị trên biểu mẫu sau khi lưu phiếu thành công.
        /// Không đụng vào hàng chờ Coordinator và không xóa thông báo chốt cân đang hiển thị 4s,
        /// đồng thời giữ nguyên nếu đã có xe nối đuôi mới vừa quẹt thẻ.
        /// </summary>
        private void ClearFormInputsOnly()
        {
            IsWeightLocked = false;
            LockedWeight = 0;

            if (_coordinator.HasPendingVehicle) return;

            LicensePlate = "";
            CustomerName = "";
            RfidInput = "";
        }

        private void ResetForm()
        {
            LicensePlate = ""; CustomerName = ""; RfidInput = "";
            IsWeightLocked = false; LockedWeight = 0;
            CameraStatus = "Camera Online";
            CameraMessage = string.Empty;
            _guidanceAutoHideCts?.Cancel();
            _coordinator.ClearPendingData();
            _coordinator.CancelPendingTimeout();
        }

        private void ShowCameraMessage(string msg, bool autoHide = true)
        {
            _guidanceAutoHideCts?.Cancel();
            _guidanceAutoHideCts = null;

            // [PLAN-338] Luôn gói gọn về đúng 1 dòng duy nhất để bảo vệ chiều cao thanh OSD Camera
            string singleLineMsg = string.IsNullOrWhiteSpace(msg)
                ? string.Empty
                : msg.Replace("\r\n", " • ").Replace("\n", " • ").Trim();

            CameraMessage = singleLineMsg;

            if (autoHide && !string.IsNullOrWhiteSpace(singleLineMsg))
            {
                _guidanceAutoHideCts = new CancellationTokenSource();
                var token = _guidanceAutoHideCts.Token;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(4000, token);
                        if (!token.IsCancellationRequested)
                        {
                            Application.Current?.Dispatcher?.InvokeAsync(() =>
                            {
                                CameraMessage = string.Empty;
                            });
                        }
                    }
                    catch (OperationCanceledException) { }
                }, token);
            }
        }

        public void Dispose()
        {
            _guidanceAutoHideCts?.Cancel();
            _guidanceAutoHideCts?.Dispose();
            _rfidScanningDelayTimer?.Dispose();
            _rfidScanningDelayTimer = null;
            _scaleService.WeightChanged -= OnScaleWeightChangedUiUpdate;
            _coordinator.FormResetRequested -= OnFormResetRequested;
            _coordinator.CameraMessageRequested -= OnCameraMessageRequested;
            _coordinator.RfidCaptured -= OnRfidCaptured;
            _coordinator.PendingTimeoutStartRequested -= OnPendingTimeoutStartRequested;
            _coordinator.HardwareStatusChanged -= OnHardwareStatusChanged;
            _coordinator.RfidScanningStateChanged -= OnRfidScanningStateChanged;
            _alarmService.HardwareStatusChanged -= OnAlarmHardwareStatusChanged;
            _automationService.DataChanged -= OnBackgroundDataChanged;
            _cameraService.HardwareStatusChanged        -= OnCameraHardwareStatusChanged;
            _cameraService.Reconnecting                 -= OnCameraReconnecting;
            _cameraService.Reconnected                  -= OnCameraReconnected;
            _ = _cameraService.StopRealPlayAsync();
            _calibrationTimer?.Dispose();
            _saveLock.Dispose();
        }
    }
}