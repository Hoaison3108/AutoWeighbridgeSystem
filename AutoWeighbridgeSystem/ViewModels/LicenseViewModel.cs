using System;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AutoWeighbridgeSystem.Services;

namespace AutoWeighbridgeSystem.ViewModels
{
    public partial class LicenseViewModel : ObservableObject
    {
        private readonly LicenseService _licenseService;
        private readonly IUserNotificationService _notificationService;
        private readonly AppSession _appSession;

        [ObservableProperty] private string _hardwareId = string.Empty;
        [ObservableProperty] private string _expiryDate = string.Empty;
        [ObservableProperty] private string _remainingDays = string.Empty;
        [ObservableProperty] private string _licenseStatus = string.Empty;
        [ObservableProperty] private string _customerName = "Chưa đăng ký";
        [ObservableProperty] private string _stationCode = "KSRD-LTS-01";
        [ObservableProperty] private string _tier = "EnterprisePro";
        [ObservableProperty] private string _licenseKeyInput = string.Empty;
        [ObservableProperty] private string _statusColor = "#00E676";
        [ObservableProperty] private bool _isAdmin;

        public LicenseViewModel(LicenseService licenseService, IUserNotificationService notificationService, AppSession appSession)
        {
            _licenseService = licenseService;
            _notificationService = notificationService;
            _appSession = appSession;
            RefreshLicenseInfo();
            IsAdmin = _appSession.Role == "Admin";
        }

        [RelayCommand]
        private void RefreshLicenseInfo()
        {
            HardwareId = _licenseService.MachineId;
            RemainingDays = _licenseService.GetRemainingDays();

            switch (_licenseService.CurrentStatus)
            {
                case AutoWeighbridgeSystem.Services.LicenseStatus.Valid:
                    if (_licenseService.CurrentLicense != null)
                    {
                        ExpiryDate = _licenseService.CurrentLicense.IsPerpetual
                            ? "Vĩnh viễn (Không thời hạn)"
                            : _licenseService.CurrentLicense.ExpiryDate.ToString("dd/MM/yyyy HH:mm");
                        CustomerName = _licenseService.CurrentLicense.CustomerName;
                        StationCode = _licenseService.CurrentLicense.StationCode;
                        Tier = _licenseService.CurrentLicense.Tier;
                    }
                    LicenseStatus = "ĐÃ KÍCH HOẠT CHÍNH THỨC";
                    StatusColor = "#00E676";
                    break;

                case AutoWeighbridgeSystem.Services.LicenseStatus.TrialActive:
                    ExpiryDate = _licenseService.CurrentLicense?.ExpiryDate.ToString("dd/MM/yyyy HH:mm") ?? "N/A";
                    CustomerName = "DÙNG THỬ (7 NGÀY)";
                    StationCode = "TRIAL-7D";
                    Tier = "Dùng thử đánh giá hệ thống";
                    LicenseStatus = "ĐANG DÙNG THỬ (7 NGÀY)";
                    StatusColor = "#2196F3";
                    break;

                case AutoWeighbridgeSystem.Services.LicenseStatus.TrialExpired:
                    ExpiryDate = "Đã hết hạn 7 ngày";
                    CustomerName = "Chưa đăng ký";
                    StationCode = "TRIAL-EXPIRED";
                    Tier = "Hết hạn dùng thử";
                    LicenseStatus = "HẾT HẠN DÙNG THỬ";
                    StatusColor = "#FF5252";
                    break;

                case AutoWeighbridgeSystem.Services.LicenseStatus.Expired:
                    ExpiryDate = _licenseService.CurrentLicense?.ExpiryDate.ToString("dd/MM/yyyy HH:mm") ?? "Đã hết hạn";
                    CustomerName = _licenseService.CurrentLicense?.CustomerName ?? "Chưa đăng ký";
                    StationCode = _licenseService.CurrentLicense?.StationCode ?? "--";
                    Tier = _licenseService.CurrentLicense?.Tier ?? "--";
                    LicenseStatus = "BẢN QUYỀN ĐÃ HẾT HẠN";
                    StatusColor = "#FF5252";
                    break;

                case AutoWeighbridgeSystem.Services.LicenseStatus.ClockTampered:
                    ExpiryDate = "Khóa an toàn";
                    CustomerName = "CẢNH BÁO LÙI GIỜ HỆ THỐNG";
                    StationCode = "CLOCK-TAMPER";
                    Tier = "Khóa bảo vệ đồng hồ";
                    LicenseStatus = "LỖI ĐỒNG HỒ WINDOWS";
                    StatusColor = "#FF9800";
                    break;

                case AutoWeighbridgeSystem.Services.LicenseStatus.MachineMismatch:
                    ExpiryDate = "N/A";
                    CustomerName = "Chưa đăng ký";
                    LicenseStatus = "MÃ MÁY KHÔNG KHỚP";
                    StatusColor = "#FF5252";
                    break;

                case AutoWeighbridgeSystem.Services.LicenseStatus.InvalidSignature:
                    ExpiryDate = "N/A";
                    CustomerName = "Chưa đăng ký";
                    LicenseStatus = "CHỮ KÝ BẢN QUYỀN KHÔNG HỢP LỆ";
                    StatusColor = "#FF5252";
                    break;

                default:
                    ExpiryDate = "N/A";
                    CustomerName = "Chưa đăng ký";
                    LicenseStatus = "CHƯA KÍCH HOẠT";
                    StatusColor = "#888888";
                    break;
            }
        }

        [RelayCommand]
        private void CopyHardwareId()
        {
            Clipboard.SetText(HardwareId);
            _notificationService.ShowInfo("Đã sao chép Mã máy (HWID) vào bộ nhớ tạm.", "THÔNG BÁO");
        }

        [RelayCommand]
        private void ActivateLicense()
        {
            var openFileDialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Tệp bản quyền (*.lic;*.txt;*.dat)|*.lic;*.txt;*.dat|Tất cả tệp (*.*)|*.*",
                Title = "Chọn tệp giấy phép bản quyền (*.lic)"
            };

            if (openFileDialog.ShowDialog() == true)
            {
                var result = _licenseService.ActivateFromFile(openFileDialog.FileName);
                if (result.Success)
                {
                    RefreshLicenseInfo();
                    _notificationService.ShowInfo(result.Message, "THÀNH CÔNG");
                }
                else
                {
                    ShowErrorMessage(result.Status, result.Message);
                }
            }
        }

        [RelayCommand]
        private void ActivateByKey()
        {
            if (string.IsNullOrWhiteSpace(LicenseKeyInput))
            {
                _notificationService.ShowWarning("Vui lòng dán chuỗi mã kích hoạt bản quyền (KSRD2...).", "CHƯA NHẬP MÃ");
                return;
            }

            var result = _licenseService.ActivateFromKey(LicenseKeyInput);
            if (result.Success)
            {
                LicenseKeyInput = string.Empty;
                RefreshLicenseInfo();
                _notificationService.ShowInfo(result.Message, "THÀNH CÔNG");
            }
            else
            {
                ShowErrorMessage(result.Status, result.Message);
            }
        }

        [RelayCommand]
        private void DeactivateLicense()
        {
            bool confirm = _notificationService.Confirm(
                "Bạn có chắc chắn muốn hủy bản quyền trên máy tính này không? \nThao tác này sẽ đưa hệ thống về trạng thái dùng thử hoặc khóa các tính năng chính.",
                "XÁC NHẬN HỦY BẢN QUYỀN");

            if (confirm)
            {
                try
                {
                    _licenseService.DeactivateLicense();
                    RefreshLicenseInfo();
                    _notificationService.ShowWarning("Đã hủy bản quyền. Vui lòng kích hoạt lại để sử dụng.", "THÔNG BÁO");
                }
                catch (Exception ex)
                {
                    _notificationService.ShowError("Lỗi khi hủy bản quyền: " + ex.Message);
                }
            }
        }

        private void ShowErrorMessage(AutoWeighbridgeSystem.Services.LicenseStatus status, string customMessage = "")
        {
            string msg = !string.IsNullOrWhiteSpace(customMessage) ? customMessage : status switch
            {
                AutoWeighbridgeSystem.Services.LicenseStatus.NoLicense => "Tệp tin chọn không hợp lệ hoặc không tồn tại.",
                AutoWeighbridgeSystem.Services.LicenseStatus.Expired => "Bản quyền này đã hết hạn sử dụng.",
                AutoWeighbridgeSystem.Services.LicenseStatus.TrialExpired => "Thời gian dùng thử 7 ngày đã kết thúc.",
                AutoWeighbridgeSystem.Services.LicenseStatus.MachineMismatch => "Mã máy trong tệp bản quyền không khớp với máy này.",
                AutoWeighbridgeSystem.Services.LicenseStatus.ClockTampered => "Phát hiện sai lệch đồng hồ hệ thống. Vui lòng đồng bộ lại giờ máy tính.",
                AutoWeighbridgeSystem.Services.LicenseStatus.InvalidSignature => "Chữ ký số ECDSA P-256 không hợp lệ hoặc mã bản quyền đã bị từ chối.",
                _ => "Xác thực bản quyền không thành công."
            };

            _notificationService.ShowError(msg, "LỖI BẢN QUYỀN");
        }
    }
}
