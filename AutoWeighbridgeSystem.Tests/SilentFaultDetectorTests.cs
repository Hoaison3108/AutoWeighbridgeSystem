using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Common;
using AutoWeighbridgeSystem.Models;
using AutoWeighbridgeSystem.Services;
using Microsoft.Extensions.Configuration;

namespace AutoWeighbridgeSystem.Tests
{
    public class SilentFaultDetectorTests : IDisposable
    {
        private readonly string _tempHistoryPath;
        private DateTime _fakeUtcNow = new(2027, 1, 2, 3, 0, 0, DateTimeKind.Utc);
        private readonly List<string> _sentTelegramUrls = new();

        public SilentFaultDetectorTests()
        {
            _tempHistoryPath = Path.Combine(Path.GetTempPath(), $"incidents_test_{Guid.NewGuid():N}.json");
        }

        private IConfiguration CreateTestConfig(bool withTelegram = true)
        {
            var dict = new Dictionary<string, string?>
            {
                ["GeneralSettings:StationName"] = "TRẠM TEST",
                ["ScaleSettings:MinWeightThreshold"] = "200",
                ["ScaleSettings:ComPort"] = "COM4",
                ["RfidSettings:ScaleIn:ComPort"] = "COM3",
                ["RfidSettings:ScaleOut:ComPort"] = "None",
                ["RfidSettings:Desk:ComPort"] = "None",
                ["RelaySettings:ComPort"] = "None",
                ["SignalLightSettings:ComPort"] = "None",
                ["CameraSettings:IpAddress"] = "192.168.1.100",
                ["MonitorSettings:Enabled"] = "true",
                ["MonitorSettings:StuckOnScaleAlertSeconds"] = "30",
                ["MonitorSettings:StuckAfterSaveAlertSeconds"] = "120",
                ["MonitorSettings:TelegramBotToken"] = withTelegram ? "123:ABC" : "",
                ["MonitorSettings:TelegramChatId"] = withTelegram ? "-100999" : "",
                ["MonitorSettings:TelegramAlertCooldownSeconds"] = "90",
                ["MonitorSettings:PublicMonitorUrl"] = "https://quanly.designbysonk.io.vn"
            };
            return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        }

        private TelegramAlertService CreateTelegram(IConfiguration cfg)
        {
            var handler = new FakeHttpMessageHandler(req =>
            {
                _sentTelegramUrls.Add(req.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ok\":true}")
                };
            });
            return new TelegramAlertService(cfg, new HttpClient(handler), () => _fakeUtcNow);
        }

        [Fact]
        public async Task EvaluateOnceAsync_WeightNoRfid_After30s_ShouldRaiseAndSendPhoto_ThenRecover()
        {
            var cfg = CreateTestConfig();
            var telemetry = new MonitorTelemetryService(cfg, _tempHistoryPath, () => _fakeUtcNow);
            var telegram = CreateTelegram(cfg);
            var detector = new SilentFaultDetector(
                telemetry, telegram, cfg,
                _ => Task.FromResult<byte[]?>(new byte[] { 0xFF, 0xD8, 0xFF }),
                () => _fakeUtcNow);

            // Đưa thiết bị cốt lõi về Online để không kích hoạt offline
            telemetry.UpdateDeviceStatus("Scale", HardwareConnectionStatus.Online, markActivity: true);
            telemetry.UpdateDeviceStatus(ReaderRoles.ScaleIn, HardwareConnectionStatus.Online, markActivity: true);

            // Xe lên cân 15,000kg
            telemetry.UpdateScaleReading(15_000m, isStable: true, hasPendingVehicle: false);

            // Sau 20s -> chưa đủ 30s
            _fakeUtcNow = _fakeUtcNow.AddSeconds(20);
            await detector.EvaluateOnceAsync();
            Assert.Empty(telemetry.GetActiveIncidents());
            Assert.Empty(_sentTelegramUrls);

            // Sau 35s -> vượt 30s -> phải phát hiện FAULT_WEIGHT_NO_RFID và gửi sendPhoto
            _fakeUtcNow = _fakeUtcNow.AddSeconds(15);
            await detector.EvaluateOnceAsync();
            var active = telemetry.GetActiveIncidents();
            Assert.Single(active);
            Assert.Equal("FAULT_WEIGHT_NO_RFID", active[0].FaultCode);
            Assert.Contains(_sentTelegramUrls, u => u.EndsWith("/sendPhoto"));

            // Xe quẹt được thẻ RFID -> tự động Clear + gửi tin nhắn phục hồi
            telemetry.RecordRfidAccepted(ReaderRoles.ScaleIn);
            await detector.EvaluateOnceAsync();
            Assert.Empty(telemetry.GetActiveIncidents());
            Assert.Contains(_sentTelegramUrls, u => u.EndsWith("/sendMessage"));
        }

        [Fact]
        public async Task EvaluateOnceAsync_ScaleStuckAfterSave_ShouldRaiseWarningAndResolveWhenWeightDrops()
        {
            var cfg = CreateTestConfig();
            var telemetry = new MonitorTelemetryService(cfg, _tempHistoryPath, () => _fakeUtcNow);
            var telegram = CreateTelegram(cfg);
            var detector = new SilentFaultDetector(telemetry, telegram, cfg, _ => Task.FromResult<byte[]?>(null), () => _fakeUtcNow);

            telemetry.UpdateDeviceStatus("Scale", HardwareConnectionStatus.Online, markActivity: true);
            telemetry.UpdateDeviceStatus(ReaderRoles.ScaleIn, HardwareConnectionStatus.Online, markActivity: true);

            telemetry.UpdateScaleReading(22_000m, isStable: true, hasPendingVehicle: false);
            telemetry.RecordRfidAccepted(ReaderRoles.ScaleIn);
            telemetry.RecordSaveSuccess();

            // Sau 125s tải vẫn giữ nguyên -> cảnh báo FAULT_SCALE_STUCK_LOAD
            _fakeUtcNow = _fakeUtcNow.AddSeconds(125);
            await detector.EvaluateOnceAsync();
            var active = telemetry.GetActiveIncidents();
            Assert.Single(active);
            Assert.Equal("FAULT_SCALE_STUCK_LOAD", active[0].FaultCode);

            // Xe rời khỏi bàn cân (< 200kg) -> tự Clear
            telemetry.UpdateScaleReading(0m, isStable: true, hasPendingVehicle: false);
            await detector.EvaluateOnceAsync();
            Assert.Empty(telemetry.GetActiveIncidents());
        }

        [Fact]
        public async Task EvaluateOnceAsync_DeviceOffline_RespectsStartupGracePeriod_AndIgnoresDisabled()
        {
            var cfg = CreateTestConfig();
            var telemetry = new MonitorTelemetryService(cfg, _tempHistoryPath, () => _fakeUtcNow);
            var telegram = CreateTelegram(cfg);
            var detector = new SilentFaultDetector(telemetry, telegram, cfg, _ => Task.FromResult<byte[]?>(null), () => _fakeUtcNow);

            // ScaleOut cấu hình "None" -> Disabled, ScaleIn Online, Scale Offline ngay từ đầu
            telemetry.UpdateDeviceStatus(ReaderRoles.ScaleIn, HardwareConnectionStatus.Online, markActivity: true);

            // Trong 10s đầu (Startup Grace Period = 15s) -> chưa báo lỗi
            _fakeUtcNow = _fakeUtcNow.AddSeconds(10);
            await detector.EvaluateOnceAsync();
            Assert.Empty(telemetry.GetActiveIncidents());

            // Sau 20s (> 15s Grace Period và > 15s Offline) -> báo lỗi Scale, KHÔNG báo ScaleOut (Disabled)
            _fakeUtcNow = _fakeUtcNow.AddSeconds(10);
            await detector.EvaluateOnceAsync();
            var active = telemetry.GetActiveIncidents();
            Assert.Single(active);
            Assert.Equal("FAULT_DEVICE_OFFLINE", active[0].FaultCode);
            Assert.Equal("Scale", active[0].DeviceKey);

            // Scale Online lại -> tự Clear + gửi tin nhắn phục hồi
            telemetry.UpdateDeviceStatus("Scale", HardwareConnectionStatus.Online, markActivity: true);
            await detector.EvaluateOnceAsync();
            Assert.Empty(telemetry.GetActiveIncidents());
            Assert.Equal(2, _sentTelegramUrls.Count); // 1 alert + 1 recovery
        }

        [Fact]
        public async Task ReportSaveFailureAsync_ShouldRecordAndSendTelegram_ThenNotifySaveSuccessShouldResolve()
        {
            var cfg = CreateTestConfig();
            var telemetry = new MonitorTelemetryService(cfg, _tempHistoryPath, () => _fakeUtcNow);
            var telegram = CreateTelegram(cfg);
            var detector = new SilentFaultDetector(
                telemetry, telegram, cfg,
                _ => Task.FromResult<byte[]?>(new byte[] { 0xFF, 0xD8, 0xFF }),
                () => _fakeUtcNow);

            await detector.ReportSaveFailureAsync("86C-12345", "Xe chưa khai báo khối lượng bì!");

            var active = telemetry.GetActiveIncidents();
            Assert.Single(active);
            Assert.Equal("FAULT_SAVE_FAILED", active[0].FaultCode);
            Assert.Contains(_sentTelegramUrls, u => u.EndsWith("/sendPhoto"));

            detector.NotifySaveSuccess();
            Assert.Empty(telemetry.GetActiveIncidents());
        }

        [Fact]
        public void MonitorTelemetryService_ShouldPersistAndReloadIncidentHistoryFromJson()
        {
            var cfg = CreateTestConfig(withTelegram: false);
            var t1 = new MonitorTelemetryService(cfg, _tempHistoryPath, () => _fakeUtcNow);
            t1.ReportIncident("K1", "FAULT_SAVE_FAILED", "Lỗi lưu", "Chi tiết lỗi", MonitorIncidentSeverity.Critical);

            Assert.True(File.Exists(_tempHistoryPath));

            var t2 = new MonitorTelemetryService(cfg, _tempHistoryPath, () => _fakeUtcNow);
            var snapshot = t2.GetSnapshot();
            Assert.Single(snapshot.IncidentHistory);
            Assert.Equal("FAULT_SAVE_FAILED", snapshot.IncidentHistory[0].FaultCode);
        }

        [Fact]
        public async Task TelegramAlertService_ShouldRespectCooldownByFaultCode()
        {
            var cfg = CreateTestConfig();
            var telegram = CreateTelegram(cfg);

            var incident = new MonitorIncident
            {
                FaultCode = "FAULT_SAVE_FAILED",
                Title = "Lỗi lưu",
                Message = "Test cooldown",
                Severity = MonitorIncidentSeverity.Critical
            };

            Assert.True(await telegram.SendIncidentAlertAsync(incident));
            // Sau 30s (< 90s cooldown) -> bị chặn
            _fakeUtcNow = _fakeUtcNow.AddSeconds(30);
            Assert.False(await telegram.SendIncidentAlertAsync(incident));

            // Sau thêm 70s (tổng 100s > 90s) -> gửi lại được
            _fakeUtcNow = _fakeUtcNow.AddSeconds(70);
            Assert.True(await telegram.SendIncidentAlertAsync(incident));
        }

        [Fact]
        public async Task EvaluateOnceAsync_ScaleStuckInConnectingOver15s_ShouldAlertOnceAndRecoverOnOnline()
        {
            var cfg = CreateTestConfig();
            var telemetry = new MonitorTelemetryService(cfg, _tempHistoryPath, () => _fakeUtcNow);
            var telegram = CreateTelegram(cfg);
            var detector = new SilentFaultDetector(telemetry, telegram, cfg, _ => Task.FromResult<byte[]?>(null), () => _fakeUtcNow);

            telemetry.UpdateDeviceStatus(ReaderRoles.ScaleIn, HardwareConnectionStatus.Online, markActivity: true);
            telemetry.UpdateDeviceStatus("Scale", HardwareConnectionStatus.Connecting);

            _fakeUtcNow = _fakeUtcNow.AddSeconds(20);
            await detector.EvaluateOnceAsync();
            var active = telemetry.GetActiveIncidents();
            Assert.Single(active);
            Assert.Equal("FAULT_DEVICE_OFFLINE", active[0].FaultCode);
            Assert.Single(_sentTelegramUrls);

            // Chuyển sang Online -> xóa lỗi và gửi tin phục hồi
            telemetry.UpdateDeviceStatus("Scale", HardwareConnectionStatus.Online, markActivity: true);
            await detector.EvaluateOnceAsync();
            Assert.Empty(telemetry.GetActiveIncidents());
            Assert.Equal(2, _sentTelegramUrls.Count);
        }

        public void Dispose()
        {
            try { if (File.Exists(_tempHistoryPath)) File.Delete(_tempHistoryPath); } catch { }
        }

        private sealed class FakeHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(_responder(request));
        }
    }
}
