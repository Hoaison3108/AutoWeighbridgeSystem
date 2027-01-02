using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Data;
using AutoWeighbridgeSystem.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Web Server Read-Only nhúng bằng <see cref="HttpListener"/> (0 dependency ngoài, không cần ASP.NET Core Runtime).
    /// Phục vụ giao diện <c>MonitorWeb/index.html</c>, <c>/api/status</c> và <c>/api/snapshot.jpg</c>
    /// với giới hạn tối đa 2 phiên xem đồng thời và xác thực AccessPin + Rate Limit.
    /// </summary>
    public sealed class MonitorHttpServer : IDisposable
    {
        private const int TokenLifetimeHours = 12;
        private const int SessionTimeoutSeconds = 15;
        private const int MaxPinAttempts = 5;
        private const int PinLockoutMinutes = 5;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly MonitorTelemetryService _telemetry;
        private readonly IConfiguration _configuration;
        private readonly Func<CancellationToken, Task<byte[]?>> _captureSnapshotAsync;
        private readonly IDbContextFactory<AppDbContext>? _dbContextFactory;
        private readonly string _indexHtmlPath;
        private readonly Func<DateTime> _utcNow;

        private readonly ConcurrentDictionary<string, DateTime> _validTokens = new();
        private readonly ConcurrentDictionary<string, DateTime> _activeSessions = new();
        private readonly ConcurrentDictionary<string, PinAttemptState> _pinAttempts = new();
        private readonly object _sessionLock = new();

        private HttpListener? _listener;
        private CancellationTokenSource? _cts;
        private Task? _listenTask;

        public int ListeningPort { get; private set; }
        public bool IsRunning => _listener is { IsListening: true };

        public MonitorHttpServer(
            MonitorTelemetryService telemetry,
            IConfiguration configuration,
            Func<CancellationToken, Task<byte[]?>> captureSnapshotAsync,
            string? webRootPath = null,
            Func<DateTime>? utcNow = null,
            IDbContextFactory<AppDbContext>? dbContextFactory = null)
        {
            _telemetry = telemetry;
            _configuration = configuration;
            _captureSnapshotAsync = captureSnapshotAsync;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _dbContextFactory = dbContextFactory;

            string root = webRootPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MonitorWeb");
            _indexHtmlPath = Path.Combine(root, "index.html");
        }

        public void Start(int? overridePort = null)
        {
            var settings = MonitorSettings.FromConfiguration(_configuration);
            if (!settings.Enabled && !overridePort.HasValue)
            {
                Log.Information("[MONITOR_HTTP] MonitorSettings:Enabled = false — bỏ qua khởi động Web Server.");
                return;
            }

            Stop();

            int port = overridePort ?? settings.Port;
            string host = string.IsNullOrWhiteSpace(settings.BindHost) ? "127.0.0.1" : settings.BindHost.Trim();
            string prefix = $"http://{host}:{port}/";

            try
            {
                var listener = new HttpListener();
                listener.Prefixes.Add(prefix);
                listener.Start();

                _listener = listener;
                ListeningPort = port;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _listenTask = Task.Run(() => AcceptLoopAsync(listener, token), token);

                Log.Information("[MONITOR_HTTP] ✅ Đã mở Web Monitor Read-Only tại {Prefix}", prefix);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[MONITOR_HTTP] Không thể mở HttpListener tại {Prefix}", prefix);
                if (overridePort.HasValue) throw;
            }
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
            try { _cts?.Dispose(); } catch { }
            _listener = null;
            _cts = null;
        }

        private async Task AcceptLoopAsync(HttpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested && listener.IsListening)
            {
                HttpListenerContext? context = null;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleRequestSafeAsync(context, token), token);
                }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    Log.Warning(ex, "[MONITOR_HTTP] Lỗi nhận kết nối HTTP");
                    if (context != null)
                    {
                        try { context.Response.Abort(); } catch { }
                    }
                }
            }
        }

        private async Task HandleRequestSafeAsync(HttpListenerContext ctx, CancellationToken token)
        {
            try
            {
                await HandleRequestAsync(ctx, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "[MONITOR_HTTP] Lỗi xử lý request {Url}", ctx.Request.RawUrl);
                try
                {
                    ctx.Response.StatusCode = 500;
                    ctx.Response.Close();
                }
                catch { }
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
        {
            string path = ctx.Request.Url?.AbsolutePath?.TrimEnd('/') ?? string.Empty;
            if (string.IsNullOrEmpty(path)) path = "/";

            if (ctx.Request.HttpMethod == "GET" && (path == "/" || path.Equals("/index.html", StringComparison.OrdinalIgnoreCase)))
            {
                await ServeIndexHtmlAsync(ctx.Response).ConfigureAwait(false);
                return;
            }

            if (ctx.Request.HttpMethod == "GET" && path.Equals("/fonts/dseg7.ttf", StringComparison.OrdinalIgnoreCase))
            {
                await ServeFontAsync(ctx.Response).ConfigureAwait(false);
                return;
            }

            if (ctx.Request.HttpMethod == "POST" && path.Equals("/api/auth", StringComparison.OrdinalIgnoreCase))
            {
                await HandleAuthAsync(ctx).ConfigureAwait(false);
                return;
            }

            if (ctx.Request.HttpMethod == "GET" && path.Equals("/api/status", StringComparison.OrdinalIgnoreCase))
            {
                if (!AuthorizeAndAcquireSlot(ctx, out int errorCode, out string errorMsg))
                {
                    await WriteJsonAsync(ctx.Response, errorCode, new { error = errorMsg }).ConfigureAwait(false);
                    return;
                }

                var snapshot = _telemetry.GetSnapshot();
                await WriteJsonAsync(ctx.Response, 200, snapshot).ConfigureAwait(false);
                return;
            }

            if (ctx.Request.HttpMethod == "GET" && path.Equals("/api/tickets/today", StringComparison.OrdinalIgnoreCase))
            {
                if (!AuthorizeAndAcquireSlot(ctx, out int errorCode, out string errorMsg))
                {
                    await WriteJsonAsync(ctx.Response, errorCode, new { error = errorMsg }).ConfigureAwait(false);
                    return;
                }

                var result = await QueryTodayTicketsAsync(ct).ConfigureAwait(false);
                await WriteJsonAsync(ctx.Response, 200, result).ConfigureAwait(false);
                return;
            }

            if (ctx.Request.HttpMethod == "GET" && path.Equals("/api/snapshot.jpg", StringComparison.OrdinalIgnoreCase))
            {
                if (!AuthorizeAndAcquireSlot(ctx, out int errorCode, out string errorMsg))
                {
                    await WriteJsonAsync(ctx.Response, errorCode, new { error = errorMsg }).ConfigureAwait(false);
                    return;
                }

                byte[]? jpeg = await _captureSnapshotAsync(ct).ConfigureAwait(false);
                if (jpeg == null || jpeg.Length == 0)
                {
                    await WriteJsonAsync(ctx.Response, 404, new { error = "Camera chưa sẵn sàng hoặc không chụp được ảnh." }).ConfigureAwait(false);
                    return;
                }

                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "image/jpeg";
                ctx.Response.Headers["Cache-Control"] = "no-store";
                ctx.Response.ContentLength64 = jpeg.Length;
                await ctx.Response.OutputStream.WriteAsync(jpeg, 0, jpeg.Length, ct).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            await WriteJsonAsync(ctx.Response, 404, new { error = "Not Found" }).ConfigureAwait(false);
        }

        private async Task ServeIndexHtmlAsync(HttpListenerResponse response)
        {
            string html = File.Exists(_indexHtmlPath)
                ? await File.ReadAllTextAsync(_indexHtmlPath, Encoding.UTF8).ConfigureAwait(false)
                : "<html><body><h3>MonitorWeb/index.html not found</h3></body></html>";

            byte[] bytes = Encoding.UTF8.GetBytes(html);
            response.StatusCode = 200;
            response.ContentType = "text/html; charset=utf-8";
            response.Headers["Cache-Control"] = "no-store";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            response.Close();
        }

        private static async Task ServeFontAsync(HttpListenerResponse response)
        {
            string fontPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "Fonts", "DSEG7Classic-Bold.ttf");
            if (!File.Exists(fontPath))
            {
                response.StatusCode = 404;
                response.Close();
                return;
            }

            byte[] bytes = await File.ReadAllBytesAsync(fontPath).ConfigureAwait(false);
            response.StatusCode = 200;
            response.ContentType = "font/ttf";
            response.Headers["Cache-Control"] = "public, max-age=86400";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            response.Close();
        }

        private async Task HandleAuthAsync(HttpListenerContext ctx)
        {
            string clientIp = GetClientIp(ctx.Request);
            var now = _utcNow();

            if (_pinAttempts.TryGetValue(clientIp, out var attempt) && attempt.LockedUntilUtc > now)
            {
                await WriteJsonAsync(ctx.Response, 429, new
                {
                    error = "Bạn đã nhập sai PIN quá nhiều lần. Vui lòng thử lại sau 5 phút."
                }).ConfigureAwait(false);
                return;
            }

            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            string? pin = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("pin", out var pinEl))
                    pin = pinEl.GetString();
            }
            catch { }

            var settings = MonitorSettings.FromConfiguration(_configuration);
            if (!string.Equals(pin?.Trim(), settings.AccessPin.Trim(), StringComparison.Ordinal))
            {
                var updated = _pinAttempts.AddOrUpdate(
                    clientIp,
                    _ => new PinAttemptState(1, DateTime.MinValue),
                    (_, prev) =>
                    {
                        int count = prev.LockedUntilUtc != DateTime.MinValue && prev.LockedUntilUtc <= now ? 1 : prev.FailedCount + 1;
                        DateTime lockUntil = count >= MaxPinAttempts ? now.AddMinutes(PinLockoutMinutes) : DateTime.MinValue;
                        return new PinAttemptState(count, lockUntil);
                    });

                Log.Warning("[MONITOR_HTTP] Sai AccessPin từ IP {Ip} (lần {Count}/{Max}).", clientIp, updated.FailedCount, MaxPinAttempts);
                await WriteJsonAsync(ctx.Response, 401, new { error = "Mã PIN không đúng." }).ConfigureAwait(false);
                return;
            }

            _pinAttempts.TryRemove(clientIp, out _);
            string token = Guid.NewGuid().ToString("N");
            _validTokens[token] = now.AddHours(TokenLifetimeHours);

            await WriteJsonAsync(ctx.Response, 200, new { token }).ConfigureAwait(false);
        }

        private bool AuthorizeAndAcquireSlot(HttpListenerContext ctx, out int statusCode, out string errorMessage)
        {
            string? token = ctx.Request.Headers["X-Monitor-Token"];
            var now = _utcNow();

            if (string.IsNullOrWhiteSpace(token) || !_validTokens.TryGetValue(token, out DateTime expiresAt) || expiresAt <= now)
            {
                if (!string.IsNullOrWhiteSpace(token)) _validTokens.TryRemove(token, out _);
                statusCode = 401;
                errorMessage = "Phiên đăng nhập không hợp lệ hoặc đã hết hạn.";
                return false;
            }

            string sessionId = ctx.Request.Headers["X-Viewer-Session"] ?? token;
            int maxClients = Math.Max(1, MonitorSettings.FromConfiguration(_configuration).MaxClients);

            lock (_sessionLock)
            {
                foreach (var kv in _activeSessions.ToArray())
                {
                    if ((now - kv.Value).TotalSeconds > SessionTimeoutSeconds)
                    {
                        _activeSessions.TryRemove(kv.Key, out _);
                    }
                }

                if (_activeSessions.ContainsKey(sessionId))
                {
                    _activeSessions[sessionId] = now;
                    statusCode = 200;
                    errorMessage = string.Empty;
                    return true;
                }

                if (_activeSessions.Count >= maxClients)
                {
                    statusCode = 429;
                    errorMessage = $"Đã đạt giới hạn tối đa {maxClients} người xem đồng thời.";
                    return false;
                }

                _activeSessions[sessionId] = now;
                statusCode = 200;
                errorMessage = string.Empty;
                return true;
            }
        }

        private async Task<object> QueryTodayTicketsAsync(CancellationToken ct)
        {
            if (_dbContextFactory == null)
            {
                return new { totalCount = 0, pendingCount = 0, tickets = Array.Empty<object>() };
            }

            try
            {
                DateTime today = DateTime.Today;
                await using var db = await _dbContextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                var list = await db.WeighingTickets
                    .AsNoTracking()
                    .Where(t => t.TimeIn >= today)
                    .OrderByDescending(t => t.TimeIn)
                    .Select(t => new
                    {
                        t.TicketID,
                        t.LicensePlate,
                        t.CustomerName,
                        t.ProductName,
                        t.GrossWeight,
                        t.TareWeight,
                        t.NetWeight,
                        t.TimeIn,
                        t.TimeOut,
                        t.IsVoid,
                        Status = t.IsVoid ? "Đã Hủy" : (t.TimeOut.HasValue ? "Đã Hoàn Thành" : "Đợi cân lần 2")
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                int totalCount = list.Count(t => !t.IsVoid);
                int pendingCount = list.Count(t => !t.IsVoid && !t.TimeOut.HasValue);

                return new
                {
                    totalCount,
                    pendingCount,
                    tickets = list
                };
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[MONITOR_HTTP] Lỗi truy vấn danh sách phiếu cân trong ngày");
                return new { totalCount = 0, pendingCount = 0, tickets = Array.Empty<object>() };
            }
        }

        private static string GetClientIp(HttpListenerRequest request)
        {
            string? cfIp = request.Headers["CF-Connecting-IP"];
            if (!string.IsNullOrWhiteSpace(cfIp)) return cfIp.Trim();

            string? xff = request.Headers["X-Forwarded-For"];
            if (!string.IsNullOrWhiteSpace(xff))
            {
                string first = xff.Split(',')[0].Trim();
                if (!string.IsNullOrEmpty(first)) return first;
            }

            return request.RemoteEndPoint?.Address?.ToString() ?? "unknown";
        }

        private static async Task WriteJsonAsync(HttpListenerResponse response, int statusCode, object payload)
        {
            string json = JsonSerializer.Serialize(payload, JsonOptions);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            response.StatusCode = statusCode;
            response.ContentType = "application/json; charset=utf-8";
            response.Headers["Cache-Control"] = "no-store";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            response.Close();
        }

        public void Dispose() => Stop();

        private sealed record PinAttemptState(int FailedCount, DateTime LockedUntilUtc);
    }
}
