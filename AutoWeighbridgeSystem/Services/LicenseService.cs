using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeighbridgeSystem.Data;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace AutoWeighbridgeSystem.Services
{
    public enum LicenseStatus
    {
        NoLicense,
        TrialActive,
        Valid,
        Expired,
        TrialExpired,
        ClockTampered,
        MachineMismatch,
        InvalidSignature
    }

    public class LicenseData
    {
        public string MachineId { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string StationCode { get; set; } = "KSRD-LTS-01";
        public string Tier { get; set; } = "EnterprisePro";
        public string LicenseId { get; set; } = string.Empty;
        public DateTime ExpiryDate { get; set; }
        public DateTime IssuedAtUtc { get; set; }
        public bool IsPerpetual { get; set; }
    }

    public sealed class LicensePayloadV2
    {
        public int FormatVersion { get; set; } = 2;
        public string ProductCode { get; set; } = "KSRD_WEIGH_LTS_V2";
        public string LicenseId { get; set; } = string.Empty;
        public DateTime IssuedAtUtc { get; set; }
        public DateTime? ExpiresAtUtc { get; set; }
        public bool IsPerpetual { get; set; }
        public string MachineId { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string StationCode { get; set; } = "KSRD-LTS-01";
        public string Tier { get; set; } = "EnterprisePro";
        public string Notes { get; set; } = string.Empty;
    }

    public sealed class LicenseFileEnvelope
    {
        public string Product { get; set; } = string.Empty;
        public int FormatVersion { get; set; } = 2;
        public string Algorithm { get; set; } = "ECDSA-P256-SHA256";
        public string LicenseId { get; set; } = string.Empty;
        public string MachineId { get; set; } = string.Empty;
        public string CustomerName { get; set; } = string.Empty;
        public string StationCode { get; set; } = string.Empty;
        public string Tier { get; set; } = string.Empty;
        public DateTime IssuedAtUtc { get; set; }
        public DateTime? ExpiresAtUtc { get; set; }
        public bool IsPerpetual { get; set; }
        public string Token { get; set; } = string.Empty;
    }

    public sealed class LicenseService
    {
        public const string ProductCode = "KSRD_WEIGH_LTS_V2";
        public const string TokenPrefix = "KSRD2";
        public const int TrialDurationDays = 7;
        private const string LicenseFileName = "license.lic";

        /// <summary>
        /// Khóa công khai ECDSA NIST P-256 (SubjectPublicKeyInfo Base64) đồng bộ toàn diện với Key Generator v3.0 và AutoWeighbridgeSystemv2.
        /// </summary>
        public const string LicensePublicKeyBase64 =
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEosPj8WL6VTucoFIX17J9wvQblrsoeH9HwXlKWnUiXZm6A8Gp4mfMN4z0M5YUBudPNQR/SpVIbp4uyRT/8SUvlw==";

        private static readonly TimeSpan ClockRollbackTolerance = TimeSpan.FromMinutes(15);
        private static readonly JsonSerializerOptions JsonCaseInsensitive = new() { PropertyNameCaseInsensitive = true };

        private readonly IDbContextFactory<AppDbContext>? _dbContextFactory;
        private readonly HardwareIdProvider _hardwareIdProvider;
        private readonly DpapiSealStorage _sealStorage;
        private readonly object _syncLock = new();

        public event Action? LicenseStatusChanged;

        private LicenseStatus _currentStatus = LicenseStatus.NoLicense;
        public LicenseStatus CurrentStatus
        {
            get => _currentStatus;
            private set
            {
                if (_currentStatus != value)
                {
                    _currentStatus = value;
                    LicenseStatusChanged?.Invoke();
                }
            }
        }

        public LicenseData? CurrentLicense { get; private set; }
        public string MachineId => _hardwareIdProvider.GetMachineHardwareId();

        public LicenseService(
            IDbContextFactory<AppDbContext>? dbContextFactory = null,
            HardwareIdProvider? hardwareIdProvider = null,
            DpapiSealStorage? sealStorage = null)
        {
            _dbContextFactory = dbContextFactory;
            _hardwareIdProvider = hardwareIdProvider ?? new HardwareIdProvider();
            _sealStorage = sealStorage ?? new DpapiSealStorage();

            ValidateCurrentLicense();
        }

        public string GetRemainingDays()
        {
            if (CurrentStatus == LicenseStatus.ClockTampered)
                return "Lỗi giờ";

            if (CurrentLicense != null && CurrentLicense.IsPerpetual)
                return "Vĩnh viễn";

            if (CurrentStatus == LicenseStatus.Valid && CurrentLicense != null)
            {
                var remaining = CurrentLicense.ExpiryDate.Date - DateTime.Today;
                return remaining.Days > 0 ? remaining.Days.ToString() : "Hết hạn";
            }

            if (CurrentStatus == LicenseStatus.TrialActive && CurrentLicense != null)
            {
                var remaining = CurrentLicense.ExpiryDate.Date - DateTime.Today;
                return Math.Max(1, remaining.Days).ToString();
            }

            if (CurrentStatus == LicenseStatus.TrialExpired)
                return "Hết hạn thử";

            return "0";
        }

        public LicenseStatus ValidateCurrentLicense()
        {
            lock (_syncLock)
            {
                try
                {
                    string machineId = _hardwareIdProvider.GetMachineHardwareId();
                    DateTime nowUtc = DateTime.UtcNow;

                    var (sealDoc, corrupted) = _sealStorage.TryLoad();
                    sealDoc ??= new SealDocument
                    {
                        Version = 2,
                        MachineId = machineId,
                        TrialStartedUtc = nowUtc,
                        TrialExpiresAtUtc = nowUtc.AddDays(TrialDurationDays),
                        HighWaterMarkUtc = nowUtc,
                        UpdatedAtUtc = nowUtc
                    };

                    // Đồng bộ MachineId nếu mới khởi tạo
                    if (string.IsNullOrWhiteSpace(sealDoc.MachineId))
                    {
                        sealDoc.MachineId = machineId;
                    }

                    // Khởi tạo mốc dùng thử 7 ngày nếu chưa có
                    if (sealDoc.TrialStartedUtc == default)
                    {
                        sealDoc.TrialStartedUtc = nowUtc;
                        sealDoc.TrialExpiresAtUtc = nowUtc.AddDays(TrialDurationDays);
                    }

                    // 1. Kiểm tra chống tua lùi đồng hồ (Clock Rollback Detection)
                    DateTime maxRecordedTime = sealDoc.HighWaterMarkUtc;
                    DateTime? dbMaxTime = GetMaxTicketTimeUtc();
                    if (dbMaxTime.HasValue && dbMaxTime.Value > maxRecordedTime)
                    {
                        maxRecordedTime = dbMaxTime.Value;
                    }

                    if (nowUtc.Add(ClockRollbackTolerance) < maxRecordedTime)
                    {
                        Log.Warning("[LICENSE] Phát hiện lùi giờ hệ thống! Giờ hiện tại: {NowUtc}, mốc ghi nhận: {MaxTime}",
                            nowUtc, maxRecordedTime);
                        CurrentStatus = LicenseStatus.ClockTampered;
                        CurrentLicense = new LicenseData
                        {
                            MachineId = machineId,
                            CustomerName = "CẢNH BÁO: SAI LỆCH ĐỒNG HỒ HỆ THỐNG",
                            Tier = "ClockTampered"
                        };
                        return CurrentStatus;
                    }

                    // Cập nhật High-Water Mark tiến về phía trước
                    if (nowUtc > sealDoc.HighWaterMarkUtc)
                    {
                        sealDoc.HighWaterMarkUtc = nowUtc;
                    }

                    // 2. Thử khôi phục giấy phép từ file local nếu seal chưa có active token
                    string appDir = AppDomain.CurrentDomain.BaseDirectory;
                    string localLicPath = Path.Combine(appDir, LicenseFileName);
                    if (string.IsNullOrWhiteSpace(sealDoc.ActiveToken) && File.Exists(localLicPath))
                    {
                        try
                        {
                            string localContent = File.ReadAllText(localLicPath);
                            if (TryExtractAndVerifyToken(localContent, out string cleanToken, out var p, out _)
                                && p != null
                                && string.Equals(p.MachineId?.Trim(), machineId, StringComparison.OrdinalIgnoreCase))
                            {
                                sealDoc.ActiveToken = cleanToken;
                            }
                        }
                        catch { }
                    }

                    // 3. Xác thực ActiveToken (nếu có)
                    if (!string.IsNullOrWhiteSpace(sealDoc.ActiveToken))
                    {
                        if (TryExtractAndVerifyToken(sealDoc.ActiveToken, out string validToken, out LicensePayloadV2? payload, out string err)
                            && payload != null)
                        {
                            if (!string.Equals(payload.MachineId?.Trim(), machineId, StringComparison.OrdinalIgnoreCase))
                            {
                                CurrentStatus = LicenseStatus.MachineMismatch;
                                CurrentLicense = null;
                                return CurrentStatus;
                            }

                            if (!payload.IsPerpetual && payload.ExpiresAtUtc.HasValue && payload.ExpiresAtUtc.Value < nowUtc)
                            {
                                CurrentStatus = LicenseStatus.Expired;
                                CurrentLicense = new LicenseData
                                {
                                    MachineId = machineId,
                                    CustomerName = payload.CustomerName,
                                    StationCode = payload.StationCode,
                                    Tier = payload.Tier,
                                    LicenseId = payload.LicenseId,
                                    ExpiryDate = payload.ExpiresAtUtc.Value.ToLocalTime(),
                                    IssuedAtUtc = payload.IssuedAtUtc,
                                    IsPerpetual = false
                                };
                                return CurrentStatus;
                            }

                            CurrentLicense = new LicenseData
                            {
                                MachineId = machineId,
                                CustomerName = payload.CustomerName,
                                StationCode = payload.StationCode,
                                Tier = payload.Tier,
                                LicenseId = payload.LicenseId,
                                ExpiryDate = payload.IsPerpetual ? DateTime.MaxValue : payload.ExpiresAtUtc?.ToLocalTime() ?? DateTime.MaxValue,
                                IssuedAtUtc = payload.IssuedAtUtc,
                                IsPerpetual = payload.IsPerpetual
                            };
                            CurrentStatus = LicenseStatus.Valid;

                            sealDoc.UpdatedAtUtc = nowUtc;
                            _sealStorage.Save(sealDoc);
                            return CurrentStatus;
                        }
                    }

                    // 4. Nếu không có ActiveToken, kiểm tra mốc Dùng thử 7 ngày (Trial)
                    if (nowUtc <= sealDoc.TrialExpiresAtUtc)
                    {
                        CurrentStatus = LicenseStatus.TrialActive;
                        CurrentLicense = new LicenseData
                        {
                            MachineId = machineId,
                            CustomerName = "DÙNG THỬ (7 NGÀY)",
                            StationCode = "TRIAL-7D",
                            Tier = "Trial (7 ngày)",
                            LicenseId = "TRIAL-AUTO-7D",
                            ExpiryDate = sealDoc.TrialExpiresAtUtc.ToLocalTime(),
                            IssuedAtUtc = sealDoc.TrialStartedUtc,
                            IsPerpetual = false
                        };
                    }
                    else
                    {
                        CurrentStatus = LicenseStatus.TrialExpired;
                        CurrentLicense = null;
                    }

                    sealDoc.UpdatedAtUtc = nowUtc;
                    _sealStorage.Save(sealDoc);
                    return CurrentStatus;
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[LICENSE] Lỗi kiểm tra bản quyền");
                    CurrentStatus = LicenseStatus.InvalidSignature;
                    return CurrentStatus;
                }
            }
        }

        public (bool Success, string Message, LicenseStatus Status) ActivateFromFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return (false, "Tệp bản quyền không tồn tại hoặc đường dẫn không hợp lệ.", LicenseStatus.NoLicense);
            }

            try
            {
                string content = File.ReadAllText(filePath, Encoding.UTF8);
                var result = ActivateFromContent(content);

                // Nếu thành công, sao chép file về thư mục gốc ứng dụng để làm backup
                if (result.Success)
                {
                    try
                    {
                        string appDir = AppDomain.CurrentDomain.BaseDirectory;
                        string destPath = Path.Combine(appDir, LicenseFileName);
                        if (!filePath.Equals(destPath, StringComparison.OrdinalIgnoreCase))
                        {
                            File.Copy(filePath, destPath, overwrite: true);
                        }
                    }
                    catch { }
                }

                return result;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[LICENSE] Lỗi khi đọc file bản quyền: {Path}", filePath);
                return (false, $"Lỗi khi đọc file bản quyền: {ex.Message}", LicenseStatus.InvalidSignature);
            }
        }

        public (bool Success, string Message, LicenseStatus Status) ActivateFromKey(string keyText)
        {
            return ActivateFromContent(keyText);
        }

        public (bool Success, string Message, LicenseStatus Status) ActivateFromContent(string rawInput)
        {
            lock (_syncLock)
            {
                try
                {
                    string machineId = _hardwareIdProvider.GetMachineHardwareId();
                    DateTime nowUtc = DateTime.UtcNow;

                    var (sealDoc, _) = _sealStorage.TryLoad();
                    sealDoc ??= new SealDocument
                    {
                        Version = 2,
                        MachineId = machineId,
                        TrialStartedUtc = nowUtc,
                        TrialExpiresAtUtc = nowUtc.AddDays(TrialDurationDays),
                        HighWaterMarkUtc = nowUtc,
                        UpdatedAtUtc = nowUtc
                    };

                    // Chống tua đồng hồ trước khi kích hoạt
                    if (nowUtc.Add(ClockRollbackTolerance) < sealDoc.HighWaterMarkUtc)
                    {
                        CurrentStatus = LicenseStatus.ClockTampered;
                        return (false,
                            $"Đồng hồ máy tính ({nowUtc.ToLocalTime():dd/MM/yyyy HH:mm}) đang bị lùi so với mốc lịch sử ({sealDoc.HighWaterMarkUtc.ToLocalTime():dd/MM/yyyy HH:mm}). Vui lòng đồng bộ lại giờ trước khi kích hoạt.",
                            LicenseStatus.ClockTampered);
                    }

                    // Xác thực token chữ ký số ECDSA P-256
                    if (!TryExtractAndVerifyToken(rawInput, out string cleanToken, out LicensePayloadV2? payload, out string verifyError))
                    {
                        return (false, verifyError, LicenseStatus.InvalidSignature);
                    }

                    if (payload == null)
                    {
                        return (false, "Không đọc được nội dung Payload của giấy phép.", LicenseStatus.InvalidSignature);
                    }

                    if (!payload.ProductCode.StartsWith("KSRD_WEIGH", StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, $"Mã sản phẩm không khớp ({payload.ProductCode}).", LicenseStatus.InvalidSignature);
                    }

                    if (payload.FormatVersion != 2)
                    {
                        return (false, $"Phiên bản định dạng giấy phép v{payload.FormatVersion} không được hỗ trợ.", LicenseStatus.InvalidSignature);
                    }

                    if (!string.Equals(payload.MachineId?.Trim(), machineId, StringComparison.OrdinalIgnoreCase))
                    {
                        return (false,
                            $"Giấy phép này cấp cho mã máy {payload.MachineId}, không khớp với mã máy hiện tại ({machineId}).",
                            LicenseStatus.MachineMismatch);
                    }

                    // Chống Replay Attack 3 lớp
                    if (sealDoc.UsedLicenseIds.Contains(payload.LicenseId))
                    {
                        return (false,
                            $"Từ chối kích hoạt: Mã giấy phép [{payload.LicenseId}] đã từng được sử dụng trước đây trên máy này (Anti-Replay).",
                            LicenseStatus.InvalidSignature);
                    }

                    string tokenSha256 = ComputeSha256Hex(cleanToken);
                    if (sealDoc.UsedTokenSha256s.Contains(tokenSha256))
                    {
                        return (false,
                            "Từ chối kích hoạt: Chuỗi chữ ký số bản quyền này đã từng được sử dụng trước đây (Anti-Replay Token).",
                            LicenseStatus.InvalidSignature);
                    }

                    if (sealDoc.LatestIssuedAtUtc.HasValue && payload.IssuedAtUtc < sealDoc.LatestIssuedAtUtc.Value)
                    {
                        return (false,
                            $"Từ chối kích hoạt: Giấy phép cấp lúc {payload.IssuedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm} cũ hơn giấy phép đã kích hoạt trước đó ({sealDoc.LatestIssuedAtUtc.Value.ToLocalTime():dd/MM/yyyy HH:mm}).",
                            LicenseStatus.InvalidSignature);
                    }

                    // Kiểm tra hết hạn
                    if (!payload.IsPerpetual && payload.ExpiresAtUtc.HasValue && payload.ExpiresAtUtc.Value <= nowUtc)
                    {
                        return (false,
                            $"Giấy phép này đã hết hạn từ ngày {payload.ExpiresAtUtc.Value.ToLocalTime():dd/MM/yyyy HH:mm}.",
                            LicenseStatus.Expired);
                    }

                    // Kích hoạt thành công: Ghi nhận vào Seal
                    sealDoc.UsedLicenseIds.Add(payload.LicenseId);
                    sealDoc.UsedTokenSha256s.Add(tokenSha256);
                    sealDoc.ActiveToken = cleanToken;
                    sealDoc.LatestIssuedAtUtc = payload.IssuedAtUtc;
                    sealDoc.HighWaterMarkUtc = nowUtc > sealDoc.HighWaterMarkUtc ? nowUtc : sealDoc.HighWaterMarkUtc;
                    sealDoc.UpdatedAtUtc = nowUtc;
                    _sealStorage.Save(sealDoc);

                    // Lưu file license.lic vào AppDir
                    try
                    {
                        string appDir = AppDomain.CurrentDomain.BaseDirectory;
                        string licPath = Path.Combine(appDir, LicenseFileName);
                        File.WriteAllText(licPath, cleanToken, Encoding.UTF8);
                    }
                    catch { }

                    CurrentLicense = new LicenseData
                    {
                        MachineId = machineId,
                        CustomerName = payload.CustomerName,
                        StationCode = payload.StationCode,
                        Tier = payload.Tier,
                        LicenseId = payload.LicenseId,
                        ExpiryDate = payload.IsPerpetual ? DateTime.MaxValue : payload.ExpiresAtUtc?.ToLocalTime() ?? DateTime.MaxValue,
                        IssuedAtUtc = payload.IssuedAtUtc,
                        IsPerpetual = payload.IsPerpetual
                    };
                    CurrentStatus = LicenseStatus.Valid;

                    Log.Information("[LICENSE] Kích hoạt thành công giấy phép {LicenseId} cho khách hàng {Customer}",
                        payload.LicenseId, payload.CustomerName);

                    return (true,
                        $"Kích hoạt thành công bản quyền cho [{payload.CustomerName}]. Hệ thống đã được mở khóa toàn diện!",
                        LicenseStatus.Valid);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[LICENSE] Lỗi kích hoạt bản quyền");
                    return (false, $"Lỗi kích hoạt: {ex.Message}", LicenseStatus.InvalidSignature);
                }
            }
        }

        public void DeactivateLicense()
        {
            lock (_syncLock)
            {
                try
                {
                    var (sealDoc, _) = _sealStorage.TryLoad();
                    if (sealDoc != null)
                    {
                        sealDoc.ActiveToken = null;
                        sealDoc.UpdatedAtUtc = DateTime.UtcNow;
                        _sealStorage.Save(sealDoc);
                    }

                    string appDir = AppDomain.CurrentDomain.BaseDirectory;
                    string licPath = Path.Combine(appDir, LicenseFileName);
                    if (File.Exists(licPath))
                    {
                        File.Delete(licPath);
                    }

                    // Xóa file cũ key.dat và license.dat nếu còn sót lại
                    string oldLic = Path.Combine(appDir, "license.dat");
                    string oldKey = Path.Combine(appDir, "key.dat");
                    if (File.Exists(oldLic)) File.Delete(oldLic);
                    if (File.Exists(oldKey)) File.Delete(oldKey);

                    ValidateCurrentLicense();
                    Log.Information("[LICENSE] Đã hủy kích hoạt bản quyền trên máy tính này.");
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "[LICENSE] Lỗi khi hủy bản quyền");
                }
            }
        }

        public static bool TryExtractAndVerifyToken(
            string rawInput,
            out string cleanToken,
            out LicensePayloadV2? payload,
            out string errorMessage)
        {
            cleanToken = string.Empty;
            payload = null;
            errorMessage = string.Empty;

            if (string.IsNullOrWhiteSpace(rawInput))
            {
                errorMessage = "Nội dung tệp hoặc mã kích hoạt đang để trống.";
                return false;
            }

            string candidate = rawInput.Trim();
            if (candidate.StartsWith('{'))
            {
                try
                {
                    var envelope = JsonSerializer.Deserialize<LicenseFileEnvelope>(candidate, JsonCaseInsensitive);
                    if (envelope == null || string.IsNullOrWhiteSpace(envelope.Token))
                    {
                        errorMessage = "Tệp .lic không đúng cấu trúc JSON hợp lệ hoặc thiếu trường Token.";
                        return false;
                    }

                    candidate = envelope.Token.Trim();
                }
                catch (Exception ex)
                {
                    errorMessage = $"Không thể phân tích tệp .lic JSON: {ex.Message}";
                    return false;
                }
            }

            // Hỗ trợ cả dán trực tiếp chuỗi KSRD2... hoặc từ file txt
            if (!candidate.StartsWith(TokenPrefix + ".", StringComparison.Ordinal))
            {
                var match = Regex.Match(candidate, @"KSRD2\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+");
                if (match.Success)
                {
                    candidate = match.Value;
                }
            }

            candidate = string.Concat(candidate.Where(c => !char.IsWhiteSpace(c)));
            string[] parts = candidate.Split('.');
            if (parts.Length != 3 || !string.Equals(parts[0], TokenPrefix, StringComparison.Ordinal))
            {
                errorMessage = "Định dạng mã kích hoạt không hợp lệ (yêu cầu chuẩn KSRD2.<Payload>.<Signature>).";
                return false;
            }

            try
            {
                byte[] payloadBytes = Base64UrlDecode(parts[1]);
                byte[] sigBytes = Base64UrlDecode(parts[2]);

                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(LicensePublicKeyBase64), out _);

                bool validSig = ecdsa.VerifyData(
                    Encoding.UTF8.GetBytes(parts[1]),
                    sigBytes,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

                if (!validSig)
                {
                    errorMessage = "Chữ ký số ECDSA P-256 không hợp lệ! Mã kích hoạt đã bị chỉnh sửa hoặc không do nhà phát hành cấp.";
                    return false;
                }

                string payloadJson = Encoding.UTF8.GetString(payloadBytes);
                payload = JsonSerializer.Deserialize<LicensePayloadV2>(payloadJson, JsonCaseInsensitive);
                if (payload == null || string.IsNullOrWhiteSpace(payload.LicenseId))
                {
                    errorMessage = "Nội dung Payload sau khi xác thực bị hỏng hoặc thiếu LicenseId.";
                    return false;
                }

                cleanToken = candidate;
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"Lỗi xác thực chữ ký số ECDSA P-256: {ex.Message}";
                return false;
            }
        }

        private DateTime? GetMaxTicketTimeUtc()
        {
            if (_dbContextFactory == null) return null;
            try
            {
                using var db = _dbContextFactory.CreateDbContext();
                if (db.WeighingTickets.Any())
                {
                    var maxTime = db.WeighingTickets.Max(t => t.TimeIn);
                    return maxTime.Kind switch
                    {
                        DateTimeKind.Utc => maxTime,
                        DateTimeKind.Local => maxTime.ToUniversalTime(),
                        _ => DateTime.SpecifyKind(maxTime, DateTimeKind.Local).ToUniversalTime()
                    };
                }
            }
            catch
            {
                // Bỏ qua lỗi DB nếu chưa tạo bảng hoặc kết nối lỗi
            }
            return null;
        }

        private static string ComputeSha256Hex(string input)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(hash);
        }

        private static byte[] Base64UrlDecode(string input)
        {
            string padded = input.Replace('-', '+').Replace('_', '/');
            int mod = padded.Length % 4;
            if (mod > 0)
            {
                padded += new string('=', 4 - mod);
            }

            return Convert.FromBase64String(padded);
        }
    }
}
