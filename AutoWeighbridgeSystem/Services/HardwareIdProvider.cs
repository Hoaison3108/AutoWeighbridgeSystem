using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace AutoWeighbridgeSystem.Services;

/// <summary>
/// Sinh mã định danh phần cứng (Hardware ID - HWID) bất biến theo máy tính.
/// Trích xuất từ Registry 64-bit MachineGuid + BaseBoardProduct + MachineName + ProcessorCount.
/// </summary>
public sealed class HardwareIdProvider
{
    public string GetMachineHardwareId()
    {
        string machineGuid = ReadRegistryValue(
            @"SOFTWARE\Microsoft\Cryptography",
            "MachineGuid") ?? "UNKNOWN-GUID";

        string baseBoard = ReadRegistryValue(
            @"HARDWARE\DESCRIPTION\System\BIOS",
            "BaseBoardProduct") ?? "UNKNOWN-BOARD";

        string raw = $"KSRD_V2|{machineGuid.Trim()}|{baseBoard.Trim()}|{Environment.MachineName}|{Environment.ProcessorCount}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        string hex = Convert.ToHexString(hash)[..16];

        return $"KSRD-{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..16]}";
    }

    private static string? ReadRegistryValue(string subKeyPath, string valueName)
    {
        try
        {
            using var baseKey64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key64 = baseKey64.OpenSubKey(subKeyPath);
            var val64 = key64?.GetValue(valueName)?.ToString();
            if (!string.IsNullOrWhiteSpace(val64))
            {
                return val64;
            }
        }
        catch
        {
            // Fallback sang RegistryView mặc định bên dưới
        }

        try
        {
            using var baseKeyDefault = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default);
            using var keyDefault = baseKeyDefault.OpenSubKey(subKeyPath);
            return keyDefault?.GetValue(valueName)?.ToString();
        }
        catch
        {
            return null;
        }
    }
}

