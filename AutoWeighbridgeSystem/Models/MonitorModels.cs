using System;
using System.Collections.Generic;
using AutoWeighbridgeSystem.Common;
using Microsoft.Extensions.Configuration;

namespace AutoWeighbridgeSystem.Models
{
    /// <summary>Cấu hình hệ thống giám sát và cảnh báo Telegram (đọc từ appsettings.json).</summary>
    public sealed class MonitorSettings
    {
        public bool Enabled { get; set; } = true;
        public string BindHost { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 8888;
        public int MaxClients { get; set; } = 2;
        public string AccessPin { get; set; } = "123456";
        public string PublicMonitorUrl { get; set; } = "https://quanly.designbysonk.io.vn";
        public int StuckOnScaleAlertSeconds { get; set; } = 30;
        public int StuckAfterSaveAlertSeconds { get; set; } = 120;
        public string TelegramBotToken { get; set; } = string.Empty;
        public string TelegramChatId { get; set; } = string.Empty;
        public int TelegramAlertCooldownSeconds { get; set; } = 90;
        public string CloudflareTunnelToken { get; set; } = string.Empty;
        public bool AutoStartCloudflareTunnel { get; set; } = false;

        public static MonitorSettings FromConfiguration(IConfiguration configuration)
        {
            var s = new MonitorSettings();
            if (bool.TryParse(configuration["MonitorSettings:Enabled"], out bool en)) s.Enabled = en;
            if (!string.IsNullOrWhiteSpace(configuration["MonitorSettings:BindHost"])) s.BindHost = configuration["MonitorSettings:BindHost"]!;
            if (int.TryParse(configuration["MonitorSettings:Port"], out int p)) s.Port = p;
            if (int.TryParse(configuration["MonitorSettings:MaxClients"], out int mc)) s.MaxClients = mc;
            if (!string.IsNullOrWhiteSpace(configuration["MonitorSettings:AccessPin"])) s.AccessPin = configuration["MonitorSettings:AccessPin"]!;
            if (!string.IsNullOrWhiteSpace(configuration["MonitorSettings:PublicMonitorUrl"])) s.PublicMonitorUrl = configuration["MonitorSettings:PublicMonitorUrl"]!;
            if (int.TryParse(configuration["MonitorSettings:StuckOnScaleAlertSeconds"], out int ss)) s.StuckOnScaleAlertSeconds = ss;
            if (int.TryParse(configuration["MonitorSettings:StuckAfterSaveAlertSeconds"], out int sa)) s.StuckAfterSaveAlertSeconds = sa;
            s.TelegramBotToken = configuration["MonitorSettings:TelegramBotToken"] ?? string.Empty;
            s.TelegramChatId = configuration["MonitorSettings:TelegramChatId"] ?? string.Empty;
            if (int.TryParse(configuration["MonitorSettings:TelegramAlertCooldownSeconds"], out int cd)) s.TelegramAlertCooldownSeconds = cd;
            s.CloudflareTunnelToken = configuration["MonitorSettings:CloudflareTunnelToken"] ?? string.Empty;
            if (bool.TryParse(configuration["MonitorSettings:AutoStartCloudflareTunnel"], out bool ast)) s.AutoStartCloudflareTunnel = ast;
            return s;
        }
    }

    /// <summary>Trạng thái sức khỏe chi tiết của một thành phần phần cứng hoặc dịch vụ.</summary>
    public sealed record DeviceHealthInfo
    {
        public string DeviceKey { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public HardwareConnectionStatus Status { get; init; } = HardwareConnectionStatus.Offline;
        public DateTime? LastActivityUtc { get; init; }
        public DateTime LastStatusChangedUtc { get; init; } = DateTime.UtcNow;
        public string? LastError { get; init; }
    }

    /// <summary>Mức độ nghiêm trọng của sự cố giám sát.</summary>
    public enum MonitorIncidentSeverity
    {
        Warning,
        Critical
    }

    /// <summary>Bản ghi một sự cố âm thầm hoặc lỗi nghiệp vụ được phát hiện.</summary>
    public sealed record MonitorIncident
    {
        public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
        public string FaultCode { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public MonitorIncidentSeverity Severity { get; init; } = MonitorIncidentSeverity.Critical;
        public string? DeviceKey { get; init; }
        public decimal? WeightKg { get; init; }
        public DateTime OccurredAtUtc { get; init; } = DateTime.UtcNow;
        public DateTime? ResolvedAtUtc { get; init; }
        public bool IsActive => ResolvedAtUtc == null;
        public bool TelegramNotified { get; init; }
    }

    /// <summary>Ảnh chụp toàn trạng thái trạm cân tại một thời điểm (dùng cho Web Monitor Read-only).</summary>
    public sealed record MonitorStatusSnapshot(
        string StationName,
        DateTime GeneratedAtUtc,
        decimal CurrentWeight,
        bool IsScaleStable,
        bool HasPendingVehicle,
        IReadOnlyList<DeviceHealthInfo> Devices,
        IReadOnlyList<MonitorIncident> ActiveIncidents,
        IReadOnlyList<MonitorIncident> IncidentHistory);
}
