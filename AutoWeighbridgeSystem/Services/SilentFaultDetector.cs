using System;
using System.Threading;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Common;
using AutoWeighbridgeSystem.Models;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Bộ phát hiện lỗi âm thầm (Silent Fault Detection Engine) chạy ngầm mỗi 2 giây:
    /// - FAULT_WEIGHT_NO_RFID: Xe đỗ trên cân quá ngưỡng nhưng không có thẻ RFID.
    /// - FAULT_SCALE_STUCK_LOAD: Sau khi lưu xong nhưng tải giữ nguyên bất thường quá lâu.
    /// - FAULT_SAVE_FAILED: Lưu phiếu tự động thất bại.
    /// - FAULT_DEVICE_OFFLINE: Thiết bị cốt lõi mất kết nối > 15s (sau Startup Grace Period 15s).
    /// </summary>
    public sealed class SilentFaultDetector : IDisposable
    {
        private const int StartupGracePeriodSeconds = 15;
        private const int DeviceOfflineAlertSeconds = 15;
        private const string KeyWeightNoRfid = "FAULT_WEIGHT_NO_RFID";
        private const string KeyScaleStuckLoad = "FAULT_SCALE_STUCK_LOAD";
        private const string KeySaveFailed = "FAULT_SAVE_FAILED";

        private static readonly string[] CoreDevices = { "Scale", ReaderRoles.ScaleIn, ReaderRoles.ScaleOut };

        private readonly MonitorTelemetryService _telemetry;
        private readonly TelegramAlertService _telegram;
        private readonly IConfiguration _configuration;
        private readonly Func<CancellationToken, Task<byte[]?>> _captureSnapshotAsync;
        private readonly Func<DateTime> _utcNow;
        private readonly DateTime _startedAtUtc;

        private MonitorSettings CurrentSettings => MonitorSettings.FromConfiguration(_configuration);

        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        public SilentFaultDetector(
            MonitorTelemetryService telemetry,
            TelegramAlertService telegram,
            IConfiguration configuration,
            Func<CancellationToken, Task<byte[]?>> captureSnapshotAsync,
            Func<DateTime>? utcNow = null)
        {
            _telemetry = telemetry;
            _telegram = telegram;
            _configuration = configuration;
            _captureSnapshotAsync = captureSnapshotAsync;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _startedAtUtc = _utcNow();
        }

        public void Start()
        {
            if (!CurrentSettings.Enabled)
            {
                Log.Information("[FAULT_DETECTOR] MonitorSettings:Enabled = false — bỏ qua khởi động.");
                return;
            }

            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            _loopTask = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                        await EvaluateOnceAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "[FAULT_DETECTOR] Lỗi trong vòng lặp kiểm tra lỗi âm thầm");
                    }
                }
            }, token);

            Log.Information("[FAULT_DETECTOR] Đã khởi động bộ phát hiện lỗi âm thầm (chu kỳ 2s).");
        }

        /// <summary>Chạy một chu kỳ kiểm tra toàn bộ rule (public để unit test gọi trực tiếp).</summary>
        public async Task EvaluateOnceAsync(CancellationToken ct = default)
        {
            if (!CurrentSettings.Enabled) return;
            var now = _utcNow();

            await EvaluateDeviceOfflineAsync(now, ct).ConfigureAwait(false);
            await EvaluateWeightNoRfidAsync(now, ct).ConfigureAwait(false);
            await EvaluateScaleStuckLoadAsync(now, ct).ConfigureAwait(false);
        }

        /// <summary>Ghi nhận tức thời lỗi lưu phiếu tự động và đẩy Telegram kèm ảnh Camera.</summary>
        public async Task ReportSaveFailureAsync(string? licensePlate, string reason, CancellationToken ct = default)
        {
            string plate = string.IsNullOrWhiteSpace(licensePlate) ? "Không rõ biển số" : licensePlate.Trim();
            var incident = _telemetry.RecordTransientIncident(
                KeySaveFailed,
                KeySaveFailed,
                $"Lưu phiếu thất bại ({plate})",
                $"Xe {plate}: {reason}",
                MonitorIncidentSeverity.Critical,
                deviceKey: "Database",
                weightKg: _telemetry.CurrentWeight);

            byte[]? jpeg = await SafeCaptureSnapshotAsync(ct).ConfigureAwait(false);
            if (await _telegram.SendIncidentAlertAsync(incident, jpeg, ct).ConfigureAwait(false))
            {
                _telemetry.MarkTelegramNotified(KeySaveFailed);
            }
        }

        /// <summary>Xóa cảnh báo lỗi lưu phiếu khi lượt lưu tiếp theo thành công.</summary>
        public void NotifySaveSuccess()
        {
            _telemetry.RecordSaveSuccess();
            _telemetry.ResolveIncident(KeySaveFailed);
        }

        private async Task EvaluateDeviceOfflineAsync(DateTime now, CancellationToken ct)
        {
            if ((now - _startedAtUtc).TotalSeconds < StartupGracePeriodSeconds)
                return;

            foreach (var dev in _telemetry.GetDevices())
            {
                if (Array.IndexOf(CoreDevices, dev.DeviceKey) < 0) continue;
                if (dev.Status == HardwareConnectionStatus.Disabled) continue;

                string key = $"{KeyDevicePrefix}{dev.DeviceKey}";

                if (dev.Status == HardwareConnectionStatus.Online)
                {
                    var resolved = _telemetry.ResolveIncident(key);
                    if (resolved != null && resolved.TelegramNotified)
                    {
                        await _telegram.SendRecoveryAlertAsync(resolved, ct).ConfigureAwait(false);
                    }
                    continue;
                }

                if ((now - dev.LastStatusChangedUtc).TotalSeconds >= DeviceOfflineAlertSeconds)
                {
                    string reason = dev.Status == HardwareConnectionStatus.Connecting
                        ? $"{dev.DisplayName} mở cổng nhưng chưa nhận được dữ liệu > {DeviceOfflineAlertSeconds}s."
                        : $"{dev.DisplayName} mất kết nối liên tục > {DeviceOfflineAlertSeconds}s.";

                    var (incident, isNew) = _telemetry.ReportIncident(
                        key,
                        "FAULT_DEVICE_OFFLINE",
                        $"{dev.DisplayName} mất kết nối",
                        reason,
                        MonitorIncidentSeverity.Critical,
                        deviceKey: dev.DeviceKey);

                    if (isNew)
                    {
                        if (await _telegram.SendIncidentAlertAsync(incident, null, ct).ConfigureAwait(false))
                        {
                            _telemetry.MarkTelegramNotified(key);
                        }
                    }
                }
            }
        }

        private const string KeyDevicePrefix = "FAULT_DEVICE_OFFLINE:";

        private async Task EvaluateWeightNoRfidAsync(DateTime now, CancellationToken ct)
        {
            DateTime? occupiedSince = _telemetry.WeightOccupiedSinceUtc;
            bool isOccupied = occupiedSince.HasValue && _telemetry.CurrentWeight >= _telemetry.MinWeightThreshold;

            bool hasRfidOrSaved = isOccupied && (
                (_telemetry.LastRfidAcceptedUtc.HasValue && _telemetry.LastRfidAcceptedUtc.Value >= occupiedSince!.Value) ||
                (_telemetry.LastSavedAtUtc.HasValue && _telemetry.LastSavedAtUtc.Value >= occupiedSince!.Value));

            if (!isOccupied || hasRfidOrSaved)
            {
                var resolved = _telemetry.ResolveIncident(KeyWeightNoRfid);
                if (resolved != null && resolved.TelegramNotified)
                {
                    await _telegram.SendRecoveryAlertAsync(resolved, ct).ConfigureAwait(false);
                }
                return;
            }

            int thresholdSec = Math.Max(5, CurrentSettings.StuckOnScaleAlertSeconds);
            if ((now - occupiedSince!.Value).TotalSeconds >= thresholdSec)
            {
                var (incident, isNew) = _telemetry.ReportIncident(
                    KeyWeightNoRfid,
                    KeyWeightNoRfid,
                    "Xe trên cân chưa nhận thẻ RFID",
                    $"Xe tải trọng {_telemetry.CurrentWeight:N0} kg đứng trên cân > {thresholdSec}s nhưng chưa nhận được thẻ RFID hợp lệ.",
                    MonitorIncidentSeverity.Critical,
                    deviceKey: ReaderRoles.ScaleIn,
                    weightKg: _telemetry.CurrentWeight);

                if (isNew)
                {
                    byte[]? jpeg = await SafeCaptureSnapshotAsync(ct).ConfigureAwait(false);
                    if (await _telegram.SendIncidentAlertAsync(incident, jpeg, ct).ConfigureAwait(false))
                    {
                        _telemetry.MarkTelegramNotified(KeyWeightNoRfid);
                    }
                }
            }
        }

        private async Task EvaluateScaleStuckLoadAsync(DateTime now, CancellationToken ct)
        {
            DateTime? occupiedSince = _telemetry.WeightOccupiedSinceUtc;
            DateTime? lastSaved = _telemetry.LastSavedAtUtc;

            bool isStuckAfterSave =
                occupiedSince.HasValue &&
                lastSaved.HasValue &&
                _telemetry.CurrentWeight >= _telemetry.MinWeightThreshold &&
                lastSaved.Value >= occupiedSince.Value;

            if (!isStuckAfterSave)
            {
                var resolved = _telemetry.ResolveIncident(KeyScaleStuckLoad);
                if (resolved != null && resolved.TelegramNotified)
                {
                    await _telegram.SendRecoveryAlertAsync(resolved, ct).ConfigureAwait(false);
                }
                return;
            }

            int thresholdSec = Math.Max(15, CurrentSettings.StuckAfterSaveAlertSeconds);
            if ((now - lastSaved!.Value).TotalSeconds >= thresholdSec)
            {
                var (incident, isNew) = _telemetry.ReportIncident(
                    KeyScaleStuckLoad,
                    KeyScaleStuckLoad,
                    "Tải trọng trên cân giữ nguyên quá lâu",
                    $"Sau khi lưu phiếu > {thresholdSec}s nhưng đầu cân vẫn giữ {_telemetry.CurrentWeight:N0} kg.",
                    MonitorIncidentSeverity.Warning,
                    deviceKey: "Scale",
                    weightKg: _telemetry.CurrentWeight);

                if (isNew)
                {
                    byte[]? jpeg = await SafeCaptureSnapshotAsync(ct).ConfigureAwait(false);
                    if (await _telegram.SendIncidentAlertAsync(incident, jpeg, ct).ConfigureAwait(false))
                    {
                        _telemetry.MarkTelegramNotified(KeyScaleStuckLoad);
                    }
                }
            }
        }

        private async Task<byte[]?> SafeCaptureSnapshotAsync(CancellationToken ct)
        {
            try
            {
                return await _captureSnapshotAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[FAULT_DETECTOR] Không thể chụp ảnh Camera đính kèm cảnh báo.");
                return null;
            }
        }

        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { }
            try { _cts?.Dispose(); } catch { }
            _cts = null;
        }
    }
}
