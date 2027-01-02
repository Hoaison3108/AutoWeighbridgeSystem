using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using AutoWeighbridgeSystem.Models;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AutoWeighbridgeSystem.Services
{
    /// <summary>
    /// Dịch vụ đẩy cảnh báo lỗi và thông báo phục hồi qua Telegram Bot API.
    /// Chạy bất đồng bộ với timeout ngắn (5s) và Cooldown chống spam theo từng mã lỗi.
    /// </summary>
    public sealed class TelegramAlertService : IDisposable
    {
        private readonly IConfiguration _configuration;
        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly Func<DateTime> _utcNow;
        private readonly ConcurrentDictionary<string, DateTime> _lastSentByFaultCode = new(StringComparer.OrdinalIgnoreCase);

        private MonitorSettings CurrentSettings => MonitorSettings.FromConfiguration(_configuration);
        private string StationName => _configuration["GeneralSettings:StationName"] ?? "TRẠM CÂN TỰ ĐỘNG";

        public bool IsConfigured
        {
            get
            {
                var s = CurrentSettings;
                return !string.IsNullOrWhiteSpace(s.TelegramBotToken) &&
                       !string.IsNullOrWhiteSpace(s.TelegramChatId);
            }
        }

        public TelegramAlertService(
            IConfiguration configuration,
            HttpClient? httpClient = null,
            Func<DateTime>? utcNow = null)
        {
            _configuration = configuration;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);

            if (httpClient != null)
            {
                _httpClient = httpClient;
                _ownsHttpClient = false;
            }
            else
            {
                _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                _ownsHttpClient = true;
            }
        }

        public async Task<bool> SendIncidentAlertAsync(
            MonitorIncident incident,
            byte[]? snapshotJpeg = null,
            CancellationToken ct = default)
        {
            var settings = CurrentSettings;
            if (string.IsNullOrWhiteSpace(settings.TelegramBotToken) || string.IsNullOrWhiteSpace(settings.TelegramChatId))
                return false;

            var now = _utcNow();
            int cooldownSec = Math.Max(10, settings.TelegramAlertCooldownSeconds);
            if (_lastSentByFaultCode.TryGetValue(incident.FaultCode, out DateTime lastSent))
            {
                if ((now - lastSent).TotalSeconds < cooldownSec)
                {
                    return false;
                }
            }

            string caption = BuildAlertText(incident, settings);
            bool sent = false;

            if (snapshotJpeg is { Length: > 0 })
            {
                sent = await TrySendPhotoAsync(settings.TelegramBotToken, settings.TelegramChatId, caption, snapshotJpeg, ct).ConfigureAwait(false);
            }

            if (!sent)
            {
                sent = await TrySendMessageAsync(settings.TelegramBotToken, settings.TelegramChatId, caption, ct).ConfigureAwait(false);
            }

            if (sent)
            {
                _lastSentByFaultCode[incident.FaultCode] = now;
            }

            return sent;
        }

        public async Task<bool> SendRecoveryAlertAsync(MonitorIncident resolvedIncident, CancellationToken ct = default)
        {
            var settings = CurrentSettings;
            if (string.IsNullOrWhiteSpace(settings.TelegramBotToken) || string.IsNullOrWhiteSpace(settings.TelegramChatId))
                return false;

            string text =
                $"✅ ĐÃ PHỤC HỒI\n" +
                $"🏭 Trạm: {StationName}\n" +
                $"🔧 Mã sự cố: {resolvedIncident.FaultCode}\n" +
                $"📝 Nội dung: {resolvedIncident.Title}\n" +
                $"🕒 Thời gian: {DateTime.Now:HH:mm:ss dd/MM/yyyy}";

            return await TrySendMessageAsync(settings.TelegramBotToken, settings.TelegramChatId, text, ct).ConfigureAwait(false);
        }

        /// <summary>Gửi tin nhắn kiểm tra trực tiếp bằng Token &amp; ChatId (dùng cho nút Test trên UI).</summary>
        public async Task<bool> SendTestAlertAsync(string botToken, string chatId, byte[]? snapshotJpeg = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(botToken) || string.IsNullOrWhiteSpace(chatId))
                return false;

            var settings = CurrentSettings;
            string urlLine = !string.IsNullOrWhiteSpace(settings.PublicMonitorUrl)
                ? $"\n🔗 Link giám sát: {settings.PublicMonitorUrl}"
                : string.Empty;

            string text =
                $"✅ [TEST] KẾT NỐI TELEGRAM THÀNH CÔNG\n" +
                $"🏭 Trạm: {StationName}\n" +
                $"🕒 Thời gian: {DateTime.Now:HH:mm:ss dd/MM/yyyy}" +
                $"{urlLine}";

            if (snapshotJpeg is { Length: > 0 })
            {
                if (await TrySendPhotoAsync(botToken, chatId, text, snapshotJpeg, ct).ConfigureAwait(false))
                    return true;
            }

            return await TrySendMessageAsync(botToken, chatId, text, ct).ConfigureAwait(false);
        }

        private string BuildAlertText(MonitorIncident incident, MonitorSettings settings)
        {
            string icon = incident.Severity == MonitorIncidentSeverity.Critical ? "🚨" : "⚠️";
            string weightLine = incident.WeightKg.HasValue ? $"\n⚖️ Trọng lượng: {incident.WeightKg.Value:N0} kg" : string.Empty;
            string urlLine = !string.IsNullOrWhiteSpace(settings.PublicMonitorUrl)
                ? $"\n🔗 Giám sát: {settings.PublicMonitorUrl}"
                : string.Empty;

            return
                $"{icon} CẢNH BÁO TRẠM CÂN\n" +
                $"🏭 Trạm: {StationName}\n" +
                $"❗ Mã lỗi: {incident.FaultCode}\n" +
                $"📝 Chi tiết: {incident.Message}" +
                $"{weightLine}\n" +
                $"🕒 Lúc: {DateTime.Now:HH:mm:ss dd/MM/yyyy}" +
                $"{urlLine}";
        }

        private async Task<bool> TrySendPhotoAsync(string botToken, string chatId, string caption, byte[] jpegBytes, CancellationToken ct)
        {
            try
            {
                string url = $"https://api.telegram.org/bot{botToken.Trim()}/sendPhoto";
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(chatId.Trim()), "chat_id");
                form.Add(new StringContent(caption), "caption");

                var fileContent = new ByteArrayContent(jpegBytes);
                fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse("image/jpeg");
                form.Add(fileContent, "photo", "snapshot.jpg");

                using var resp = await _httpClient.PostAsync(url, form, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    Log.Warning("[TELEGRAM] sendPhoto trả về HTTP {StatusCode}", resp.StatusCode);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[TELEGRAM] Lỗi gửi ảnh cảnh báo Telegram");
                return false;
            }
        }

        private async Task<bool> TrySendMessageAsync(string botToken, string chatId, string text, CancellationToken ct)
        {
            try
            {
                string url = $"https://api.telegram.org/bot{botToken.Trim()}/sendMessage";
                using var content = new FormUrlEncodedContent(new[]
                {
                    new System.Collections.Generic.KeyValuePair<string, string>("chat_id", chatId.Trim()),
                    new System.Collections.Generic.KeyValuePair<string, string>("text", text)
                });

                using var resp = await _httpClient.PostAsync(url, content, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    Log.Warning("[TELEGRAM] sendMessage trả về HTTP {StatusCode}", resp.StatusCode);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[TELEGRAM] Lỗi gửi tin nhắn cảnh báo Telegram");
                return false;
            }
        }

        public void Dispose()
        {
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }
    }
}
