using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Models;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Quản lý Cloudflare Tunnel (<c>cloudflared.exe</c>) trực tiếp từ phần mềm:
    /// - Chế độ Managed Process (không cần Admin): bật/tắt linh hoạt bằng 1 click trên UI (tiện test trên Dev &amp; tắt khi không dùng).
    /// - Chế độ Windows Service (UAC 1-click): cài đặt chạy ngầm 24/7 trên máy trạm cân thực tế.
    /// </summary>
    public sealed class CloudflareTunnelService : IDisposable
    {
        private readonly IConfiguration _configuration;
        private readonly object _lock = new();
        private Process? _managedProcess;

        public event Action? StatusChanged;

        public CloudflareTunnelService(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public bool IsManagedRunning
        {
            get
            {
                lock (_lock)
                {
                    return _managedProcess != null && !_managedProcess.HasExited;
                }
            }
        }

        public string? FindCloudflaredPath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates =
            {
                Path.Combine(baseDir, "Tools", "cloudflared.exe"),
                Path.Combine(baseDir, "cloudflared.exe"),
                @"C:\Program Files (x86)\cloudflared\cloudflared.exe",
                @"C:\Program Files\cloudflared\cloudflared.exe"
            };

            foreach (var p in candidates)
            {
                if (File.Exists(p)) return p;
            }
            return null;
        }

        public bool IsWindowsServiceRunning()
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "sc.exe",
                    Arguments = "query Cloudflared",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                });
                if (proc == null) return false;
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(1000);
                return output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public string GetStatusText()
        {
            if (IsManagedRunning) return "Đang chạy (Theo phần mềm)";
            if (IsWindowsServiceRunning()) return "Đang chạy (Windows Service 24/7)";
            if (FindCloudflaredPath() == null) return "Chưa tìm thấy cloudflared.exe";
            return "Đã dừng";
        }

        public void StartIfEnabled()
        {
            var settings = MonitorSettings.FromConfiguration(_configuration);
            if (!settings.Enabled || !settings.AutoStartCloudflareTunnel) return;
            if (string.IsNullOrWhiteSpace(settings.CloudflareTunnelToken)) return;
            if (IsWindowsServiceRunning()) return;

            StartTunnel(settings.CloudflareTunnelToken);
        }

        public (bool Success, string Message) StartTunnel(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return (false, "Vui lòng nhập Cloudflare Tunnel Token.");

            if (IsWindowsServiceRunning())
                return (false, "Cloudflare Tunnel đang chạy ở chế độ Windows Service 24/7.");

            string? exePath = FindCloudflaredPath();
            if (exePath == null)
                return (false, "Không tìm thấy file cloudflared.exe trong thư mục Tools hoặc Program Files.");

            lock (_lock)
            {
                if (_managedProcess != null && !_managedProcess.HasExited)
                    return (true, "Cloudflare Tunnel đang chạy.");

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = $"tunnel --no-autoupdate run --token {token.Trim()}",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true
                    };

                    var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                    proc.Exited += (_, _) =>
                    {
                        Log.Information("[CLOUDFLARE] Tiến trình cloudflared đã dừng.");
                        StatusChanged?.Invoke();
                    };

                    if (!proc.Start())
                        return (false, "Không thể khởi chạy tiến trình cloudflared.exe.");

                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    _managedProcess = proc;

                    Log.Information("[CLOUDFLARE] ✅ Đã khởi chạy Cloudflare Tunnel (PID: {Pid}).", proc.Id);
                    StatusChanged?.Invoke();
                    return (true, "Đã bật Cloudflare Tunnel thành công!");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[CLOUDFLARE] Lỗi khởi chạy cloudflared.exe");
                    return (false, "Lỗi khởi chạy Tunnel: " + ex.Message);
                }
            }
        }

        public (bool Success, string Message) StopTunnel()
        {
            lock (_lock)
            {
                if (_managedProcess == null || _managedProcess.HasExited)
                {
                    _managedProcess = null;
                    StatusChanged?.Invoke();
                    return (true, "Cloudflare Tunnel đang ở trạng thái dừng.");
                }

                try
                {
                    _managedProcess.Kill(entireProcessTree: true);
                    _managedProcess.WaitForExit(2000);
                    _managedProcess.Dispose();
                    _managedProcess = null;
                    Log.Information("[CLOUDFLARE] ⏹ Đã dừng Cloudflare Tunnel.");
                    StatusChanged?.Invoke();
                    return (true, "Đã tắt Cloudflare Tunnel.");
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[CLOUDFLARE] Lỗi khi dừng tiến trình cloudflared");
                    return (false, "Lỗi khi tắt Tunnel: " + ex.Message);
                }
            }
        }

        public async Task<(bool Success, string Message)> InstallWindowsServiceAsync(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return (false, "Vui lòng nhập Cloudflare Tunnel Token trước khi cài Service.");

            string? exePath = FindCloudflaredPath();
            if (exePath == null)
                return (false, "Không tìm thấy file cloudflared.exe.");

            // Dừng managed process trước để tránh xung đột khi chuyển sang Service
            StopTunnel();

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"service install {token.Trim()}",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return (false, "Không thể mở tiến trình cài đặt Service.");

                await proc.WaitForExitAsync().ConfigureAwait(false);
                StatusChanged?.Invoke();

                return proc.ExitCode == 0
                    ? (true, "Đã cài đặt Cloudflare Tunnel chạy ngầm 24/7 (Windows Service) thành công!")
                    : (false, $"Cài Service trả về mã lỗi {proc.ExitCode} (hoặc Service đã tồn tại).");
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return (false, "Bạn đã hủy cấp quyền Administrator (UAC).");
            }
            catch (Exception ex)
            {
                return (false, "Lỗi cài Service: " + ex.Message);
            }
        }

        public void Dispose()
        {
            StopTunnel();
        }
    }
}
