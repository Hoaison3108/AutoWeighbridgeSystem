using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Data;
using AutoWeighbridgeSystem.Models;
using AutoWeighbridgeSystem.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace AutoWeighbridgeSystem.Tests
{
    public class MonitorHttpServerTests : IDisposable
    {
        private readonly string _tempHistoryPath;
        private readonly string _tempWebDir;
        private DateTime _fakeUtcNow = new(2027, 1, 2, 4, 0, 0, DateTimeKind.Utc);
        private MonitorHttpServer? _server;

        public MonitorHttpServerTests()
        {
            _tempHistoryPath = Path.Combine(Path.GetTempPath(), $"mon_hist_{Guid.NewGuid():N}.json");
            _tempWebDir = Path.Combine(Path.GetTempPath(), $"mon_web_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempWebDir);
            File.WriteAllText(Path.Combine(_tempWebDir, "index.html"), "<html><body>OK_MONITOR</body></html>", Encoding.UTF8);
        }

        private static int GetFreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private IConfiguration CreateConfig(int port)
        {
            var dict = new Dictionary<string, string?>
            {
                ["GeneralSettings:StationName"] = "TRẠM TEST HTTP",
                ["ScaleSettings:MinWeightThreshold"] = "200",
                ["MonitorSettings:Enabled"] = "true",
                ["MonitorSettings:BindHost"] = "127.0.0.1",
                ["MonitorSettings:Port"] = port.ToString(),
                ["MonitorSettings:MaxClients"] = "2",
                ["MonitorSettings:AccessPin"] = "654321"
            };
            return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        }

        private (MonitorHttpServer Server, HttpClient Client, MonitorTelemetryService Telemetry) StartTestServer(
            byte[]? snapshotBytes = null,
            IDbContextFactory<AppDbContext>? dbFactory = null)
        {
            int port = GetFreePort();
            var cfg = CreateConfig(port);
            var telemetry = new MonitorTelemetryService(cfg, _tempHistoryPath, () => _fakeUtcNow);
            telemetry.UpdateScaleReading(31_500m, isStable: true, hasPendingVehicle: false);

            _server = new MonitorHttpServer(
                telemetry,
                cfg,
                _ => Task.FromResult(snapshotBytes),
                _tempWebDir,
                () => _fakeUtcNow,
                dbFactory);
            _server.Start(port);

            var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            return (_server, client, telemetry);
        }

        private static async Task<string> LoginAsync(HttpClient client, string pin)
        {
            using var content = new StringContent(JsonSerializer.Serialize(new { pin }), Encoding.UTF8, "application/json");
            using var resp = await client.PostAsync("/api/auth", content);
            resp.EnsureSuccessStatusCode();
            string json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("token").GetString()!;
        }

        [Fact]
        public async Task GetIndexHtml_ShouldReturn200Html()
        {
            var (_, client, _) = StartTestServer();
            using var _ = client;

            using var resp = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            string html = await resp.Content.ReadAsStringAsync();
            Assert.Contains("OK_MONITOR", html);
        }

        [Fact]
        public async Task GetStatus_WithoutToken_ShouldReturn401()
        {
            var (_, client, _) = StartTestServer();
            using var _ = client;

            using var resp = await client.GetAsync("/api/status");
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        [Fact]
        public async Task Auth_ValidPin_ShouldReturnStatusAndSnapshotJpeg()
        {
            byte[] fakeJpeg = { 0xFF, 0xD8, 0xFF, 0xE0 };
            var (_, client, _) = StartTestServer(fakeJpeg);
            using var _ = client;

            string token = await LoginAsync(client, "654321");

            using var statusReq = new HttpRequestMessage(HttpMethod.Get, "/api/status");
            statusReq.Headers.Add("X-Monitor-Token", token);
            statusReq.Headers.Add("X-Viewer-Session", "sess-1");
            using var statusResp = await client.SendAsync(statusReq);
            Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
            string statusJson = await statusResp.Content.ReadAsStringAsync();
            Assert.Contains("31500", statusJson);

            using var snapReq = new HttpRequestMessage(HttpMethod.Get, "/api/snapshot.jpg");
            snapReq.Headers.Add("X-Monitor-Token", token);
            snapReq.Headers.Add("X-Viewer-Session", "sess-1");
            using var snapResp = await client.SendAsync(snapReq);
            Assert.Equal(HttpStatusCode.OK, snapResp.StatusCode);
            Assert.Equal("image/jpeg", snapResp.Content.Headers.ContentType?.MediaType);
            byte[] bytes = await snapResp.Content.ReadAsByteArrayAsync();
            Assert.Equal(fakeJpeg, bytes);
        }

        [Fact]
        public async Task Auth_WrongPin5Times_ShouldLockOutIpWith429()
        {
            var (_, client, _) = StartTestServer();
            using var _ = client;

            for (int i = 0; i < 5; i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth");
                req.Headers.Add("CF-Connecting-IP", "203.0.113.10");
                req.Content = new StringContent("{\"pin\":\"000000\"}", Encoding.UTF8, "application/json");
                using var r = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            }

            // Lần thứ 6 (kể cả đúng PIN) phải bị khóa 429 trong 5 phút
            using var blockedReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth");
            blockedReq.Headers.Add("CF-Connecting-IP", "203.0.113.10");
            blockedReq.Content = new StringContent("{\"pin\":\"654321\"}", Encoding.UTF8, "application/json");
            using var blockedResp = await client.SendAsync(blockedReq);
            Assert.Equal((HttpStatusCode)429, blockedResp.StatusCode);
        }

        [Fact]
        public async Task MaxClients2_ThirdViewerShouldGet429_AndAfterTimeoutShouldSucceed()
        {
            var (_, client, _) = StartTestServer();
            using var _ = client;

            string token = await LoginAsync(client, "654321");

            async Task<HttpStatusCode> PollStatus(string sessId)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "/api/status");
                req.Headers.Add("X-Monitor-Token", token);
                req.Headers.Add("X-Viewer-Session", sessId);
                using var resp = await client.SendAsync(req);
                return resp.StatusCode;
            }

            Assert.Equal(HttpStatusCode.OK, await PollStatus("viewer-1"));
            Assert.Equal(HttpStatusCode.OK, await PollStatus("viewer-2"));
            Assert.Equal((HttpStatusCode)429, await PollStatus("viewer-3"));

            // Sau 16 giây không hoạt động -> viewer-1 & viewer-2 hết hạn -> viewer-3 vào được
            _fakeUtcNow = _fakeUtcNow.AddSeconds(16);
            Assert.Equal(HttpStatusCode.OK, await PollStatus("viewer-3"));
        }

        [Fact]
        public async Task GetTodayTickets_ShouldReturnTodayTicketsAndTotals()
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"MonTickets_{Guid.NewGuid()}")
                .Options;
            var dbFactory = new TestDbContextFactory(options);

            using (var db = dbFactory.CreateDbContext())
            {
                for (int i = 1; i <= 105; i++)
                {
                    db.WeighingTickets.Add(new WeighingTicket
                    {
                        TicketID = $"270102{i:D4}",
                        LicensePlate = "86C-12345",
                        CustomerName = "Khách A",
                        ProductName = "Đá 1x2",
                        GrossWeight = 30_000m,
                        TareWeight = 10_000m,
                        NetWeight = 20_000m,
                        TimeIn = DateTime.Today.AddMinutes(i),
                        TimeOut = DateTime.Today.AddMinutes(i + 2),
                        IsVoid = false
                    });
                }
                db.WeighingTickets.Add(new WeighingTicket
                {
                    TicketID = "2701010099",
                    LicensePlate = "86C-99999",
                    CustomerName = "Khách Cũ",
                    ProductName = "Đá Bụi",
                    GrossWeight = 25_000m,
                    TareWeight = 10_000m,
                    NetWeight = 15_000m,
                    TimeIn = DateTime.Today.AddDays(-1).AddHours(15),
                    TimeOut = DateTime.Today.AddDays(-1).AddHours(15).AddMinutes(5),
                    IsVoid = false
                });
                db.SaveChanges();
            }

            var (_, client, _) = StartTestServer(dbFactory: dbFactory);
            using var _ = client;

            string token = await LoginAsync(client, "654321");
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/tickets/today");
            req.Headers.Add("X-Monitor-Token", token);
            req.Headers.Add("X-Viewer-Session", "sess-tickets");

            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            string json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(105, doc.RootElement.GetProperty("totalCount").GetInt32());
            Assert.Equal(105, doc.RootElement.GetProperty("tickets").GetArrayLength());
            Assert.Contains("2701020001", json);
            Assert.Contains("2701020105", json);
            Assert.DoesNotContain("2701010099", json);
        }

        public void Dispose()
        {
            _server?.Dispose();
            try { if (File.Exists(_tempHistoryPath)) File.Delete(_tempHistoryPath); } catch { }
            try { if (Directory.Exists(_tempWebDir)) Directory.Delete(_tempWebDir, recursive: true); } catch { }
        }
    }
}
