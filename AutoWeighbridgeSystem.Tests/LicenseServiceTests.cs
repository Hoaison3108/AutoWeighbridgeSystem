using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoWeighbridgeSystem.Services;
using Xunit;

namespace AutoWeighbridgeSystem.Tests
{
    public class LicenseServiceTests : IDisposable
    {
        private readonly string _testSealPath;

        public LicenseServiceTests()
        {
            _testSealPath = Path.Combine(Path.GetTempPath(), $"ksrd_test_seal_{Guid.NewGuid():N}.seal");
        }

        public void Dispose()
        {
            if (File.Exists(_testSealPath))
            {
                try { File.Delete(_testSealPath); } catch { }
            }
        }

        [Fact]
        public void HardwareIdProvider_ShouldGenerateValidKsrdFormat()
        {
            var provider = new HardwareIdProvider();
            string hwid = provider.GetMachineHardwareId();

            Assert.NotNull(hwid);
            Assert.Matches(@"^KSRD-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$", hwid);

            // Xác minh tính bất biến
            string hwid2 = provider.GetMachineHardwareId();
            Assert.Equal(hwid, hwid2);
        }

        [Fact]
        public void DpapiSealStorage_ShouldSaveAndLoadConsistently()
        {
            var storage = new DpapiSealStorage(_testSealPath);
            var now = DateTime.UtcNow;

            var original = new SealDocument
            {
                Version = 2,
                MachineId = "KSRD-1111-2222-3333-4444",
                TrialStartedUtc = now,
                TrialExpiresAtUtc = now.AddDays(7),
                HighWaterMarkUtc = now,
                ActiveToken = "KSRD2.TEST.TOKEN",
                UsedLicenseIds = ["LIC-001", "LIC-002"],
                UsedTokenSha256s = ["HASH1", "HASH2"],
                UpdatedAtUtc = now
            };

            storage.Save(original);
            Assert.True(File.Exists(_testSealPath));

            var (loaded, corrupted) = storage.TryLoad();
            Assert.False(corrupted);
            Assert.NotNull(loaded);
            Assert.Equal(original.MachineId, loaded!.MachineId);
            Assert.Equal(original.ActiveToken, loaded.ActiveToken);
            Assert.Equal(2, loaded.UsedLicenseIds.Count);
            Assert.Equal(2, loaded.UsedTokenSha256s.Count);
        }

        [Fact]
        public void LicenseService_InitialRun_ShouldActivate7DayTrial()
        {
            var sealStorage = new DpapiSealStorage(_testSealPath);
            var service = new LicenseService(null, new HardwareIdProvider(), sealStorage);

            Assert.Equal(LicenseStatus.TrialActive, service.CurrentStatus);
            Assert.NotNull(service.CurrentLicense);
            Assert.Equal("DÙNG THỬ (7 NGÀY)", service.CurrentLicense!.CustomerName);
            Assert.Equal("TRIAL-7D", service.CurrentLicense.StationCode);
            Assert.True(int.TryParse(service.GetRemainingDays(), out int days) && days <= 7 && days >= 1);
        }

        [Fact]
        public void LicenseService_ShouldDetectClockTampering()
        {
            var sealStorage = new DpapiSealStorage(_testSealPath);
            var futureTime = DateTime.UtcNow.AddDays(30);

            // Ghi nhận trước một mốc thời gian trong tương lai
            sealStorage.Save(new SealDocument
            {
                Version = 2,
                MachineId = new HardwareIdProvider().GetMachineHardwareId(),
                HighWaterMarkUtc = futureTime,
                TrialStartedUtc = DateTime.UtcNow,
                TrialExpiresAtUtc = DateTime.UtcNow.AddDays(7),
                UpdatedAtUtc = DateTime.UtcNow
            });

            var service = new LicenseService(null, new HardwareIdProvider(), sealStorage);
            var status = service.ValidateCurrentLicense();

            Assert.Equal(LicenseStatus.ClockTampered, status);
            Assert.Equal("Lỗi giờ", service.GetRemainingDays());
        }

        [Fact]
        public void LicenseService_EndToEnd_IssueVerifyAntiReplay()
        {
            var hwidProvider = new HardwareIdProvider();
            string machineId = hwidProvider.GetMachineHardwareId();

            string keyGenExe = @"D:\CODE\LicenseGeneratorAutoWeighBridge\publish\Tao_Key_Ban_Quyen_KSRD.exe";
            if (!File.Exists(keyGenExe))
            {
                // Bỏ qua nếu môi trường chưa build file exe generator
                return;
            }

            string outDir = Path.Combine(Path.GetTempPath(), $"ksrd_lic_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(outDir);

            try
            {
                // Cấp key bằng Tool Generator chính thức
                var psi = new ProcessStartInfo
                {
                    FileName = keyGenExe,
                    Arguments = $"--issue --hwid {machineId} --customer \"KHOÁNG SẢN RẠNG ĐÔNG TEST\" --days 365 --tier EnterprisePro --out \"{outDir}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi)!;
                string stdout = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                Assert.Equal(0, proc.ExitCode);

                string licPath = Path.Combine(outDir, "license.lic");
                Assert.True(File.Exists(licPath));

                var sealStorage = new DpapiSealStorage(_testSealPath);
                var service = new LicenseService(null, hwidProvider, sealStorage);

                // 1. Kích hoạt từ file .lic
                var result = service.ActivateFromFile(licPath);
                Assert.True(result.Success, result.Message);
                Assert.Equal(LicenseStatus.Valid, result.Status);
                Assert.Equal(LicenseStatus.Valid, service.CurrentStatus);
                Assert.Equal("KHOÁNG SẢN RẠNG ĐÔNG TEST", service.CurrentLicense?.CustomerName);
                Assert.Equal("EnterprisePro", service.CurrentLicense?.Tier);
                Assert.True(int.Parse(service.GetRemainingDays()) >= 364);

                // 2. Chống Replay Attack: Kích hoạt lại cùng một file phải bị từ chối
                var replayResult = service.ActivateFromFile(licPath);
                Assert.False(replayResult.Success);
                Assert.Contains("Anti-Replay", replayResult.Message);

                // 3. Hủy bản quyền
                service.DeactivateLicense();
                Assert.True(service.CurrentStatus is LicenseStatus.TrialActive or LicenseStatus.TrialExpired);
            }
            finally
            {
                if (Directory.Exists(outDir))
                {
                    try { Directory.Delete(outDir, true); } catch { }
                }
            }
        }
    }
}

