using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Models;
using AutoWeighbridgeSystem.Services.HikvisionSdk;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Dịch vụ quản lý Camera quan sát xe sử dụng Hikvision Native SDK (C++ x86).
    /// Tập trung tối đa vào luồng phát trực tiếp (Live View) với độ trễ siêu thấp (&lt; 50ms).
    /// </summary>
    public sealed class CameraService : IDisposable
    {
        private readonly IConfiguration _configuration;
        private readonly SemaphoreSlim _lock = new(1, 1);

        private int _userId = -1;
        private int _realPlayHandle = -1;
        private IntPtr _currentPlayWnd = IntPtr.Zero;
        private bool _isInitialized;
        private bool _isDisposed;

        private CHCNetSDK.EXCEPYIONCALLBACK? _exceptionCallback;

        public event Action<HardwareConnectionStatus>? HardwareStatusChanged;
        public event EventHandler? Reconnecting;
        public event EventHandler? Reconnected;

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        public bool IsPlaying => _realPlayHandle >= 0;
        public bool IsConnected => _userId >= 0;

        public CameraService(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        /// <summary>
        /// Khởi tạo SDK Hikvision lõi
        /// </summary>
        public bool Initialize()
        {
            if (_isInitialized) return true;

            try
            {
                // Đảm bảo Windows tìm DLL unmanaged tại thư mục chạy của app và Libs/Hikvision
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                SetDllDirectory(baseDir);

                string libsDir = Path.Combine(baseDir, "Libs", "Hikvision");
                if (Directory.Exists(libsDir))
                {
                    string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                    if (!pathEnv.Contains(libsDir))
                    {
                        Environment.SetEnvironmentVariable("PATH", $"{libsDir};{pathEnv}");
                    }
                }

                if (!CHCNetSDK.NET_DVR_Init())
                {
                    uint err = CHCNetSDK.NET_DVR_GetLastError();
                    Log.Error("[CAMERA] Khởi tạo Hikvision SDK thất bại. Mã lỗi: {ErrorCode}", err);
                    return false;
                }

                // Cấu hình timeout và tự động kết nối lại
                CHCNetSDK.NET_DVR_SetConnectTime(3000, 1);
                CHCNetSDK.NET_DVR_SetReconnect(5000, 1);

                // Giữ tham chiếu Delegate callback để GC không thu gom
                _exceptionCallback = OnExceptionReceived;
                CHCNetSDK.NET_DVR_SetExceptionCallBack_V30(0, IntPtr.Zero, _exceptionCallback, IntPtr.Zero);

                _isInitialized = true;
                Log.Information("[CAMERA] Khởi tạo Hikvision Native SDK thành công.");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[CAMERA] Lỗi ngoại lệ khi khởi tạo Hikvision SDK.");
                return false;
            }
        }

        /// <summary>
        /// Bắt đầu phát luồng Live View lên cửa sổ Win32 HWND (PictureBox).
        /// [PLAN-340] Chạy toàn bộ hàm C++ blocking của Hikvision SDK trên ThreadPool để không bao giờ gây đơ UI WPF.
        /// </summary>
        public async Task<bool> StartRealPlayAsync(IntPtr windowHandle)
        {
            if (windowHandle == IntPtr.Zero || _isDisposed) return false;

            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() => StartRealPlayInternal(windowHandle)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[CAMERA] Lỗi khởi động Live View");
                HardwareStatusChanged?.Invoke(HardwareConnectionStatus.Offline);
                return false;
            }
            finally
            {
                _lock.Release();
            }
        }

        private bool StartRealPlayInternal(IntPtr windowHandle)
        {
            if (_isDisposed) return false;

            if (!Initialize())
            {
                HardwareStatusChanged?.Invoke(HardwareConnectionStatus.Offline);
                return false;
            }

            // Nếu đang phát đúng vào handle này rồi thì giữ nguyên
            if (_realPlayHandle >= 0 && _currentPlayWnd == windowHandle)
            {
                return true;
            }

            // Dừng phát luồng cũ nếu có
            if (_realPlayHandle >= 0)
            {
                CHCNetSDK.NET_DVR_StopRealPlay(_realPlayHandle);
                _realPlayHandle = -1;
                _currentPlayWnd = IntPtr.Zero;
            }

            var (ip, port, user, pass, channel) = GetCameraSettings();
            if (string.IsNullOrEmpty(ip) || ip == "None")
            {
                HardwareStatusChanged?.Invoke(HardwareConnectionStatus.Disabled);
                return false;
            }

            // Đăng nhập camera nếu chưa có session
            if (_userId < 0)
            {
                HardwareStatusChanged?.Invoke(HardwareConnectionStatus.Connecting);
                var deviceInfo = new CHCNetSDK.NET_DVR_DEVICEINFO_V30();
                _userId = CHCNetSDK.NET_DVR_Login_V30(ip, (short)port, user, pass, ref deviceInfo);

                if (_userId < 0)
                {
                    uint err = CHCNetSDK.NET_DVR_GetLastError();
                    Log.Warning("[CAMERA] Đăng nhập Camera tại {Ip}:{Port} thất bại. Mã lỗi: {ErrorCode}", ip, port, err);
                    HardwareStatusChanged?.Invoke(HardwareConnectionStatus.Offline);
                    return false;
                }

                Log.Information("[CAMERA] Đăng nhập Camera thành công tại {Ip}:{Port} (UserID={UserId})", ip, port, _userId);
            }

            // Bắt đầu Live View
            var previewInfo = new CHCNetSDK.NET_DVR_PREVIEWINFO
            {
                hPlayWnd = windowHandle,
                lChannel = channel,
                dwStreamType = 0, // 0: Main stream (Nét cao)
                dwLinkMode = 0,   // 0: TCP
                bBlocked = false,
                dwDisplayBufNum = 1
            };

            _realPlayHandle = CHCNetSDK.NET_DVR_RealPlay_V40(_userId, ref previewInfo, null!, IntPtr.Zero);
            if (_realPlayHandle >= 0)
            {
                _currentPlayWnd = windowHandle;
                Log.Information("[CAMERA] ✅ Bắt đầu Live View thành công qua SDK (RealHandle={Handle}, HWND={Wnd})", _realPlayHandle, windowHandle);
                HardwareStatusChanged?.Invoke(HardwareConnectionStatus.Online);
                Reconnected?.Invoke(this, EventArgs.Empty);
                return true;
            }
            else
            {
                uint err = CHCNetSDK.NET_DVR_GetLastError();
                Log.Warning("[CAMERA] Khởi động RealPlay thất bại. Mã lỗi: {ErrorCode}", err);
                HardwareStatusChanged?.Invoke(HardwareConnectionStatus.Offline);
                return false;
            }
        }

        /// <summary>
        /// [PLAN-340] Dừng Live View bất đồng bộ trên ThreadPool — tuyệt đối không block UI Thread khi đóng/chuyển tab.
        /// </summary>
        public async Task StopRealPlayAsync()
        {
            if (_isDisposed) return;

            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(StopRealPlayInternal).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CAMERA] Lỗi khi dừng RealPlay bất đồng bộ");
            }
            finally
            {
                _lock.Release();
            }
        }

        public void StopRealPlay()
        {
            // [PLAN-340] Dùng timeout 500ms để tuyệt đối không treo cứng UI Thread nếu luồng Login đang chờ timeout 3s
            if (!_lock.Wait(TimeSpan.FromMilliseconds(500)))
            {
                Log.Warning("[CAMERA] Bỏ qua khóa đồng bộ StopRealPlay do luồng kết nối khác đang chạy — đẩy dừng sang luồng nền.");
                _ = StopRealPlayAsync();
                return;
            }

            try
            {
                StopRealPlayInternal();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CAMERA] Lỗi khi dừng RealPlay");
            }
            finally
            {
                _lock.Release();
            }
        }

        private void StopRealPlayInternal()
        {
            if (_realPlayHandle >= 0)
            {
                CHCNetSDK.NET_DVR_StopRealPlay(_realPlayHandle);
                Log.Information("[CAMERA] Đã dừng Live View (RealHandle={Handle})", _realPlayHandle);
                _realPlayHandle = -1;
                _currentPlayWnd = IntPtr.Zero;
            }
        }

        /// <summary>
        /// Khởi động lại kết nối Camera với cấu hình mới từ appsettings.json.
        /// </summary>
        public async Task<bool> ReconnectWithNewSettingsAsync()
        {
            IntPtr savedHwnd = IntPtr.Zero;
            await _lock.WaitAsync().ConfigureAwait(false);
            try
            {
                savedHwnd = _currentPlayWnd;

                await Task.Run(() =>
                {
                    if (_realPlayHandle >= 0)
                    {
                        CHCNetSDK.NET_DVR_StopRealPlay(_realPlayHandle);
                        Log.Information("[CAMERA] Đã ngắt luồng RealPlay cũ.");
                        _realPlayHandle = -1;
                    }

                    if (_userId >= 0)
                    {
                        CHCNetSDK.NET_DVR_Logout(_userId);
                        Log.Information("[CAMERA] Đã đăng xuất session cũ (UserId={UserId}).", _userId);
                        _userId = -1;
                    }

                    _currentPlayWnd = IntPtr.Zero;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CAMERA] Lỗi khi reset kết nối Camera");
            }
            finally
            {
                _lock.Release();
            }

            if (savedHwnd != IntPtr.Zero)
            {
                return await StartRealPlayAsync(savedHwnd).ConfigureAwait(false);
            }

            return false;
        }

        /// <summary>
        /// Chụp 1 ảnh JPEG nhẹ trực tiếp vào RAM (không cần bật Live View HWND).
        /// Tự động đăng nhập ngầm nếu chưa có session.
        /// </summary>
        public async Task<byte[]?> CaptureSnapshotJpegAsync(CancellationToken ct = default)
        {
            if (_isDisposed) return null;

            bool lockAcquired = false;
            try
            {
                lockAcquired = await _lock.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                if (!lockAcquired) return null;

                return await Task.Run(() => CaptureSnapshotInternal(), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CAMERA] Lỗi chụp ảnh snapshot trong RAM.");
                return null;
            }
            finally
            {
                if (lockAcquired) _lock.Release();
            }
        }

        private byte[]? CaptureSnapshotInternal()
        {
            if (_isDisposed || !Initialize()) return null;

            var (ip, port, user, pass, channel) = GetCameraSettings();
            if (string.IsNullOrEmpty(ip) || string.Equals(ip, "None", StringComparison.OrdinalIgnoreCase))
                return null;

            if (_userId < 0)
            {
                var deviceInfo = new CHCNetSDK.NET_DVR_DEVICEINFO_V30();
                _userId = CHCNetSDK.NET_DVR_Login_V30(ip, (short)port, user, pass, ref deviceInfo);
                if (_userId < 0)
                {
                    uint err = CHCNetSDK.NET_DVR_GetLastError();
                    Log.Warning("[CAMERA] Snapshot Login thất bại tại {Ip}:{Port}. Mã lỗi: {ErrorCode}", ip, port, err);
                    return null;
                }
            }

            var jpegPara = new CHCNetSDK.NET_DVR_JPEGPARA
            {
                wPicSize = 0xFF,    // Tự động theo độ phân giải hiện tại của Camera
                wPicQuality = 2     // Chất lượng vừa phải — nhẹ, gửi Telegram nhanh
            };

            byte[] buffer = new byte[512 * 1024];
            uint sizeReturned = 0;

            bool ok = CHCNetSDK.NET_DVR_CaptureJPEGPicture_NEW(
                _userId, channel, ref jpegPara, buffer, (uint)buffer.Length, ref sizeReturned);

            if (!ok)
            {
                // Fallback về D1 (2) nếu camera không hỗ trợ 0xFF
                jpegPara.wPicSize = 2;
                ok = CHCNetSDK.NET_DVR_CaptureJPEGPicture_NEW(
                    _userId, channel, ref jpegPara, buffer, (uint)buffer.Length, ref sizeReturned);
            }

            if (!ok || sizeReturned == 0 || sizeReturned > buffer.Length)
            {
                uint err = CHCNetSDK.NET_DVR_GetLastError();
                Log.Warning("[CAMERA] NET_DVR_CaptureJPEGPicture_NEW thất bại. Mã lỗi: {ErrorCode}", err);
                return null;
            }

            var result = new byte[sizeReturned];
            Buffer.BlockCopy(buffer, 0, result, 0, (int)sizeReturned);
            return result;
        }

        private void OnExceptionReceived(uint dwType, int lUserID, int lHandle, IntPtr pUser)
        {
            if (dwType == CHCNetSDK.EXCEPTION_RECONNECT || dwType == CHCNetSDK.EXCEPTION_ALARMRECONNECT)
            {
                Log.Information("[CAMERA] 🔄 Camera đã tự động kết nối lại (dwType={Type}, UserID={UserId})", dwType, lUserID);
                HardwareStatusChanged?.Invoke(HardwareConnectionStatus.Online);
                Reconnected?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                Log.Warning("[CAMERA] ⚠️ Camera gặp ngoại lệ SDK (dwType={Type}, UserID={UserId})", dwType, lUserID);
                HardwareStatusChanged?.Invoke(HardwareConnectionStatus.Offline);
                Reconnecting?.Invoke(this, EventArgs.Empty);
            }
        }

        private (string Ip, int Port, string User, string Pass, int Channel) GetCameraSettings()
        {
            string ip = _configuration["CameraSettings:IpAddress"] ?? "192.168.22.189";
            int port = int.TryParse(_configuration["CameraSettings:Port"], out int p) ? p : 8000;
            string user = _configuration["CameraSettings:Username"] ?? "admin";
            string pass = _configuration["CameraSettings:Password"] ?? "";
            int channel = int.TryParse(_configuration["CameraSettings:Channel"], out int ch) ? ch : 1;

            return (ip, port, user, pass, channel);
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            try
            {
                StopRealPlay();

                if (_userId >= 0)
                {
                    CHCNetSDK.NET_DVR_Logout(_userId);
                    _userId = -1;
                }

                if (_isInitialized)
                {
                    CHCNetSDK.NET_DVR_Cleanup();
                    _isInitialized = false;
                    Log.Information("[CAMERA] Đã giải phóng hoàn toàn Hikvision SDK.");
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[CAMERA] Lỗi khi giải phóng CameraService");
            }
            finally
            {
                _lock.Dispose();
            }
        }
    }
}
