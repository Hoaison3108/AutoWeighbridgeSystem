using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AutoWeighbridgeSystem.Common;
using AutoWeighbridgeSystem.Models;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Trung tâm thu thập trạng thái 9 thành phần (cân, 3 RFID, 2 Relay, Camera, Database, GoogleSheets)
    /// và quản lý danh sách sự cố <see cref="ActiveIncidents"/> / <see cref="IncidentHistory"/>.
    /// </summary>
    public sealed class MonitorTelemetryService
    {
        private const int MaxHistoryCount = 100;

        private readonly MonitorSettings _settings;
        private readonly string _stationName;
        private readonly string? _historyFilePath;
        private readonly Func<DateTime> _utcNow;

        private readonly ConcurrentDictionary<string, DeviceHealthInfo> _devices = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, MonitorIncident> _activeIncidents = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<MonitorIncident> _incidentHistory = new();
        private readonly object _stateLock = new();

        public decimal CurrentWeight { get; private set; }
        public bool IsScaleStable { get; private set; }
        public bool HasPendingVehicle { get; private set; }
        public DateTime? WeightOccupiedSinceUtc { get; private set; }
        public DateTime? LastRfidAcceptedUtc { get; private set; }
        public DateTime? LastSavedAtUtc { get; private set; }

        public decimal MinWeightThreshold { get; }

        public MonitorTelemetryService(
            IConfiguration configuration,
            string? historyFilePath = null,
            Func<DateTime>? utcNow = null)
        {
            _settings = MonitorSettings.FromConfiguration(configuration);
            _stationName = configuration["GeneralSettings:StationName"] ?? "TRẠM CÂN TỰ ĐỘNG";
            MinWeightThreshold = decimal.TryParse(configuration["ScaleSettings:MinWeightThreshold"], out decimal t) ? t : 200m;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);

            _historyFilePath = historyFilePath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs", "incidents.json");

            InitializeDevices(configuration);
            LoadHistoryFromDisk();
        }

        private void InitializeDevices(IConfiguration configuration)
        {
            var now = _utcNow();

            RegisterDevice("Scale", "Đầu cân điện tử", IsPortNone(configuration["ScaleSettings:ComPort"]) ? HardwareConnectionStatus.Disabled : HardwareConnectionStatus.Offline, now);
            RegisterDevice(ReaderRoles.ScaleIn, "RFID Làn Phải (ScaleIn)", IsPortNone(configuration["RfidSettings:ScaleIn:ComPort"]) ? HardwareConnectionStatus.Disabled : HardwareConnectionStatus.Offline, now);
            RegisterDevice(ReaderRoles.ScaleOut, "RFID Làn Trái (ScaleOut)", IsPortNone(configuration["RfidSettings:ScaleOut:ComPort"]) ? HardwareConnectionStatus.Disabled : HardwareConnectionStatus.Offline, now);
            RegisterDevice(ReaderRoles.Desk, "RFID Bàn Điều Hành (Desk)", IsPortNone(configuration["RfidSettings:Desk:ComPort"]) ? HardwareConnectionStatus.Disabled : HardwareConnectionStatus.Offline, now);
            RegisterDevice("Alarm", "Relay Chuông Báo", IsPortNone(configuration["RelaySettings:ComPort"]) ? HardwareConnectionStatus.Disabled : HardwareConnectionStatus.Offline, now);
            RegisterDevice("SignalLight", "Relay Đèn Tín Hiệu", IsPortNone(configuration["SignalLightSettings:ComPort"]) ? HardwareConnectionStatus.Disabled : HardwareConnectionStatus.Offline, now);
            RegisterDevice("Camera", "Camera Hikvision", IsPortNone(configuration["CameraSettings:IpAddress"]) ? HardwareConnectionStatus.Disabled : HardwareConnectionStatus.Offline, now);
            RegisterDevice("Database", "Cơ sở dữ liệu SQL Server", HardwareConnectionStatus.Online, now);
            RegisterDevice("GoogleSheets", "Đồng bộ Google Sheets", HardwareConnectionStatus.Online, now);
        }

        private static bool IsPortNone(string? value) =>
            string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "None", StringComparison.OrdinalIgnoreCase);

        private void RegisterDevice(string key, string displayName, HardwareConnectionStatus initialStatus, DateTime now)
        {
            _devices[key] = new DeviceHealthInfo
            {
                DeviceKey = key,
                DisplayName = displayName,
                Status = initialStatus,
                LastStatusChangedUtc = now
            };
        }

        public void UpdateDeviceStatus(string deviceKey, HardwareConnectionStatus status, string? error = null, bool markActivity = false)
        {
            var now = _utcNow();
            _devices.AddOrUpdate(
                deviceKey,
                key => new DeviceHealthInfo
                {
                    DeviceKey = key,
                    DisplayName = key,
                    Status = status,
                    LastActivityUtc = markActivity ? now : null,
                    LastStatusChangedUtc = now,
                    LastError = error
                },
                (_, existing) => existing with
                {
                    Status = status,
                    LastActivityUtc = markActivity ? now : existing.LastActivityUtc,
                    LastStatusChangedUtc = existing.Status != status ? now : existing.LastStatusChangedUtc,
                    LastError = status == HardwareConnectionStatus.Online ? null : (error ?? existing.LastError)
                });
        }

        public void UpdateScaleReading(decimal weight, bool isStable, bool hasPendingVehicle)
        {
            var now = _utcNow();
            lock (_stateLock)
            {
                CurrentWeight = weight;
                IsScaleStable = isStable;
                HasPendingVehicle = hasPendingVehicle;

                if (weight >= MinWeightThreshold)
                {
                    WeightOccupiedSinceUtc ??= now;
                }
                else
                {
                    WeightOccupiedSinceUtc = null;
                }
            }

            UpdateDeviceStatus("Scale", HardwareConnectionStatus.Online, markActivity: true);
        }

        public void UpdatePendingState(bool hasPendingVehicle)
        {
            lock (_stateLock)
            {
                HasPendingVehicle = hasPendingVehicle;
            }
        }

        public void RecordRfidAccepted(string readerRole)
        {
            var now = _utcNow();
            lock (_stateLock)
            {
                LastRfidAcceptedUtc = now;
            }
            UpdateDeviceStatus(readerRole, HardwareConnectionStatus.Online, markActivity: true);
        }

        public void RecordSaveSuccess()
        {
            var now = _utcNow();
            lock (_stateLock)
            {
                LastSavedAtUtc = now;
                HasPendingVehicle = false;
            }
            UpdateDeviceStatus("Database", HardwareConnectionStatus.Online, markActivity: true);
        }

        public (MonitorIncident Incident, bool IsNew) ReportIncident(
            string key,
            string faultCode,
            string title,
            string message,
            MonitorIncidentSeverity severity,
            string? deviceKey = null,
            decimal? weightKg = null)
        {
            if (_activeIncidents.TryGetValue(key, out var existing))
            {
                return (existing, false);
            }

            var incident = new MonitorIncident
            {
                FaultCode = faultCode,
                Title = title,
                Message = message,
                Severity = severity,
                DeviceKey = deviceKey,
                WeightKg = weightKg,
                OccurredAtUtc = _utcNow()
            };

            _activeIncidents[key] = incident;
            AppendHistory(incident);
            return (incident, true);
        }

        public MonitorIncident RecordTransientIncident(
            string key,
            string faultCode,
            string title,
            string message,
            MonitorIncidentSeverity severity,
            string? deviceKey = null,
            decimal? weightKg = null)
        {
            var incident = new MonitorIncident
            {
                FaultCode = faultCode,
                Title = title,
                Message = message,
                Severity = severity,
                DeviceKey = deviceKey,
                WeightKg = weightKg,
                OccurredAtUtc = _utcNow()
            };

            _activeIncidents[key] = incident;
            AppendHistory(incident);
            return incident;
        }

        public void MarkTelegramNotified(string key)
        {
            if (_activeIncidents.TryGetValue(key, out var existing))
            {
                var updated = existing with { TelegramNotified = true };
                _activeIncidents[key] = updated;
                UpdateHistoryItem(updated);
            }
        }

        public MonitorIncident? ResolveIncident(string key)
        {
            if (!_activeIncidents.TryRemove(key, out var existing))
            {
                return null;
            }

            var resolved = existing with { ResolvedAtUtc = _utcNow() };
            UpdateHistoryItem(resolved);
            return resolved;
        }

        public IReadOnlyList<DeviceHealthInfo> GetDevices() => _devices.Values.OrderBy(d => d.DeviceKey).ToList();

        public IReadOnlyList<MonitorIncident> GetActiveIncidents() =>
            _activeIncidents.Values.OrderByDescending(i => i.OccurredAtUtc).ToList();

        public MonitorStatusSnapshot GetSnapshot()
        {
            decimal weight;
            bool stable;
            bool pending;
            lock (_stateLock)
            {
                weight = CurrentWeight;
                stable = IsScaleStable;
                pending = HasPendingVehicle;
            }

            List<MonitorIncident> historyCopy;
            lock (_incidentHistory)
            {
                historyCopy = _incidentHistory.OrderByDescending(i => i.OccurredAtUtc).ToList();
            }

            return new MonitorStatusSnapshot(
                _stationName,
                _utcNow(),
                weight,
                stable,
                pending,
                GetDevices(),
                GetActiveIncidents(),
                historyCopy);
        }

        private void AppendHistory(MonitorIncident incident)
        {
            lock (_incidentHistory)
            {
                _incidentHistory.Add(incident);
                while (_incidentHistory.Count > MaxHistoryCount)
                {
                    _incidentHistory.RemoveAt(0);
                }
            }
            SaveHistoryToDisk();
        }

        private void UpdateHistoryItem(MonitorIncident updated)
        {
            lock (_incidentHistory)
            {
                int idx = _incidentHistory.FindIndex(i => i.Id == updated.Id);
                if (idx >= 0)
                {
                    _incidentHistory[idx] = updated;
                }
            }
            SaveHistoryToDisk();
        }

        private void LoadHistoryFromDisk()
        {
            if (string.IsNullOrWhiteSpace(_historyFilePath) || !File.Exists(_historyFilePath)) return;
            try
            {
                string json = File.ReadAllText(_historyFilePath);
                var items = JsonSerializer.Deserialize<List<MonitorIncident>>(json);
                if (items == null) return;

                var now = _utcNow();
                lock (_incidentHistory)
                {
                    _incidentHistory.Clear();
                    foreach (var item in items.TakeLast(MaxHistoryCount))
                    {
                        _incidentHistory.Add(item.ResolvedAtUtc == null
                            ? item with { ResolvedAtUtc = now }
                            : item);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MONITOR] Không thể đọc file lịch sử sự cố {Path}", _historyFilePath);
            }
        }

        private void SaveHistoryToDisk()
        {
            if (string.IsNullOrWhiteSpace(_historyFilePath)) return;
            try
            {
                string? dir = Path.GetDirectoryName(_historyFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                List<MonitorIncident> copy;
                lock (_incidentHistory)
                {
                    copy = new List<MonitorIncident>(_incidentHistory);
                }

                string json = JsonSerializer.Serialize(copy, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_historyFilePath, json);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[MONITOR] Không thể ghi file lịch sử sự cố {Path}", _historyFilePath);
            }
        }
    }
}
