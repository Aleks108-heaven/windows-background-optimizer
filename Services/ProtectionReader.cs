using System.IO;
using System.Management;
using Microsoft.Win32;

namespace BgOptimizer.Services;

/// <summary>What Microsoft Defender reports about itself; every field is null when it could not be read.</summary>
/// <param name="Mode">"Normal", "Passive Mode", "EDR Block Mode", ...: passive means another antivirus is protecting the PC.</param>
public sealed record DefenderStatus(string? Mode, bool? RealTime, bool? Tamper, DateTime? SignaturesUpdated);

/// <summary>Secure Boot, BitLocker on the system drive and Defender, as Windows reports them.</summary>
public sealed record ProtectionSnapshot(int? SecureBoot, string SystemDrive, int? BitLocker, DefenderStatus Defender);

/// <summary>
/// Reads, never changes: Secure Boot from the registry value Windows keeps for it, BitLocker's protection status of the
/// system drive (WMI, needs administrator rights, which the app has), and Defender's own status class. Each read fails on
/// its own into "cannot tell", so one missing piece (Home editions have no BitLocker class) does not hide the others.
/// </summary>
internal static class ProtectionReader
{
    public static ProtectionSnapshot Read()
    {
        var drive = (Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\").TrimEnd('\\');
        return new ProtectionSnapshot(ReadSecureBoot(), drive, ReadBitLocker(drive), ReadDefender());
    }

    private static int? ReadSecureBoot()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            return key?.GetValue("UEFISecureBootEnabled") is int v ? v : null; // absent on a PC started the legacy BIOS way
        }
        catch { return null; }
    }

    private static int? ReadBitLocker(string drive)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\CIMV2\Security\MicrosoftVolumeEncryption",
                "SELECT DriveLetter, ProtectionStatus FROM Win32_EncryptableVolume");
            using var results = searcher.Get();
            foreach (var volume in results)
                using (volume)
                    if (string.Equals(volume["DriveLetter"]?.ToString(), drive, StringComparison.OrdinalIgnoreCase))
                        return volume["ProtectionStatus"] is { } status ? Convert.ToInt32(status) : null;
        }
        catch { /* no BitLocker on this edition, or not readable */ }
        return null;
    }

    private static DefenderStatus ReadDefender()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\Microsoft\Windows\Defender",
                "SELECT AMRunningMode, RealTimeProtectionEnabled, IsTamperProtected, AntivirusSignatureLastUpdated FROM MSFT_MpComputerStatus");
            using var results = searcher.Get();
            foreach (var item in results)
                using (item)
                {
                    DateTime? updated = item["AntivirusSignatureLastUpdated"] is string dmtf && dmtf.Length > 0
                        ? ManagementDateTimeConverter.ToDateTime(dmtf) : null;
                    return new DefenderStatus(item["AMRunningMode"]?.ToString(), item["RealTimeProtectionEnabled"] as bool?,
                        item["IsTamperProtected"] as bool?, updated);
                }
        }
        catch { /* Defender removed or its class unreadable */ }
        return new DefenderStatus(null, null, null, null);
    }
}
