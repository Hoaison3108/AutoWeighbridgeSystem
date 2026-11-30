using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AutoWeighbridgeSystem.Services;

/// <summary>
/// Tài liệu niêm phong bản quyền trên ổ cứng, mã hóa bằng Windows DPAPI (LocalMachine) tại %ProgramData%.
/// Giúp giữ nguyên mốc dùng thử 7 ngày, High-Water Mark và danh sách LicenseId đã dùng kể cả khi Drop/Restore SQL Server.
/// </summary>
public sealed class SealDocument
{
    public int Version { get; set; } = 2;
    public string MachineId { get; set; } = string.Empty;
    public DateTime TrialStartedUtc { get; set; }
    public DateTime TrialExpiresAtUtc { get; set; }
    public DateTime HighWaterMarkUtc { get; set; }
    public DateTime? LatestIssuedAtUtc { get; set; }
    public string? ActiveToken { get; set; }
    public List<string> UsedLicenseIds { get; set; } = [];
    public List<string> UsedTokenSha256s { get; set; } = [];
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class DpapiSealStorage
{
    private const int CryptProtectLocalMachine = 0x4;
    private const int CryptProtectUiForbidden = 0x1;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("KSRD-WEIGH-SEAL-V2-ENTROPY-2026");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public string SealFilePath { get; }

    public DpapiSealStorage(string? customSealFilePath = null)
    {
        SealFilePath = !string.IsNullOrWhiteSpace(customSealFilePath)
            ? customSealFilePath
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "KSRD_AutoWeighbridge",
                "license.seal");
    }

    public (SealDocument? Document, bool CorruptedOrUnreadable) TryLoad()
    {
        try
        {
            if (!File.Exists(SealFilePath))
            {
                return (null, false);
            }

            byte[] protectedBytes = File.ReadAllBytes(SealFilePath);
            if (protectedBytes.Length == 0)
            {
                return (null, true);
            }

            byte[] plainBytes = Unprotect(protectedBytes, Entropy);
            string json = Encoding.UTF8.GetString(plainBytes);
            var doc = JsonSerializer.Deserialize<SealDocument>(json, JsonOptions);
            return doc == null ? (null, true) : (doc, false);
        }
        catch
        {
            return (null, true);
        }
    }

    public void Save(SealDocument document)
    {
        string? dir = Path.GetDirectoryName(SealFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(document, JsonOptions);
        byte[] plainBytes = Encoding.UTF8.GetBytes(json);
        byte[] protectedBytes = Protect(plainBytes, Entropy);

        string tempPath = SealFilePath + ".tmp";
        File.WriteAllBytes(tempPath, protectedBytes);
        File.Move(tempPath, SealFilePath, overwrite: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] Protect(byte[] plainBytes, byte[] entropyBytes)
    {
        DataBlob dataIn = default;
        DataBlob entropyBlob = default;
        DataBlob dataOut = default;

        try
        {
            dataIn = CreateBlob(plainBytes);
            entropyBlob = CreateBlob(entropyBytes);

            if (!CryptProtectData(
                    ref dataIn,
                    "KSRD_LICENSE_SEAL_V2",
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectLocalMachine | CryptProtectUiForbidden,
                    out dataOut))
            {
                throw new InvalidOperationException($"CryptProtectData thất bại (Win32={Marshal.GetLastWin32Error()}).");
            }

            byte[] result = new byte[dataOut.cbData];
            Marshal.Copy(dataOut.pbData, result, 0, dataOut.cbData);
            return result;
        }
        finally
        {
            FreeBlob(ref dataIn);
            FreeBlob(ref entropyBlob);
            if (dataOut.pbData != IntPtr.Zero)
            {
                LocalFree(dataOut.pbData);
            }
        }
    }

    private static byte[] Unprotect(byte[] protectedBytes, byte[] entropyBytes)
    {
        DataBlob dataIn = default;
        DataBlob entropyBlob = default;
        DataBlob dataOut = default;

        try
        {
            dataIn = CreateBlob(protectedBytes);
            entropyBlob = CreateBlob(entropyBytes);

            if (!CryptUnprotectData(
                    ref dataIn,
                    IntPtr.Zero,
                    ref entropyBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out dataOut))
            {
                throw new InvalidOperationException($"CryptUnprotectData thất bại (Win32={Marshal.GetLastWin32Error()}).");
            }

            byte[] result = new byte[dataOut.cbData];
            Marshal.Copy(dataOut.pbData, result, 0, dataOut.cbData);
            return result;
        }
        finally
        {
            FreeBlob(ref dataIn);
            FreeBlob(ref entropyBlob);
            if (dataOut.pbData != IntPtr.Zero)
            {
                LocalFree(dataOut.pbData);
            }
        }
    }

    private static DataBlob CreateBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob
        {
            cbData = bytes.Length,
            pbData = ptr
        };
    }

    private static void FreeBlob(ref DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(blob.pbData);
            blob.pbData = IntPtr.Zero;
            blob.cbData = 0;
        }
    }
}

