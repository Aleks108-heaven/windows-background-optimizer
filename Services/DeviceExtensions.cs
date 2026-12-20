using System.Runtime.InteropServices;

namespace BgOptimizer.Services;

/// <summary>
/// Extension drivers in use. A device has one base driver (what Win32_PnPSignedDriver reports as its InfName) and may
/// have extension INFs on top of it, which a vendor ships separately (AMD's audio bus: base amdafd.inf 25.30 plus the
/// extension amdafd.inf 26.20, both "amdafd.inf"). Windows lists the extensions in the device property
/// DEVPKEY_Device_ExtendedConfigurationIds ("oem51.inf:hardware-id,section,date,version"), which WMI's driver list does
/// not show; without it an extension in use looked unused and could have been offered for removal.
/// Read with SetupAPI in one pass over the present devices (no WMI, a few milliseconds).
/// </summary>
internal static class DeviceExtensions
{
    /// <summary>Every oemNN.inf that some present device uses as an extension driver; empty when it cannot be read.</summary>
    public static HashSet<string> InUseExtensionInfs()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DIGCF_ALLCLASSES | DIGCF_PRESENT);
        if (set == INVALID_HANDLE_VALUE) return result;
        try
        {
            var key = ExtendedConfigurationIds;
            var buffer = new byte[4096];
            for (uint i = 0; ; i++)
            {
                var info = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(set, i, ref info)) break; // ERROR_NO_MORE_ITEMS
                if (!SetupDiGetDevicePropertyW(set, ref info, ref key, out _, buffer, (uint)buffer.Length, out var size, 0) || size == 0)
                    continue; // no extensions on this device (or a list longer than 4 KB, which no device has)
                foreach (var inf in ParseInfNames(buffer, (int)size)) result.Add(inf);
            }
        }
        catch { /* best effort: the scan then labels by base drivers only, as before */ }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return result;
    }

    /// <summary>"oem51.inf:PCI\...,section,date,version" entries of a REG_MULTI_SZ buffer, reduced to the INF names.</summary>
    internal static IEnumerable<string> ParseInfNames(byte[] buffer, int size)
    {
        var text = System.Text.Encoding.Unicode.GetString(buffer, 0, Math.Min(size, buffer.Length));
        foreach (var entry in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = entry.IndexOf(':');
            var name = (colon > 0 ? entry[..colon] : entry).Trim();
            if (name.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) && name.IndexOfAny(new[] { '\\', '/' }) < 0)
                yield return name;
        }
    }

    // DEVPKEY_Device_ExtendedConfigurationIds = {540B947E-8B40-45BC-A8A2-6A0B894CBDA2}, 15
    private static DEVPROPKEY ExtendedConfigurationIds => new()
    {
        fmtid = new Guid("540B947E-8B40-45BC-A8A2-6A0B894CBDA2"),
        pid = 15,
    };

    private const uint DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDevicePropertyW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, ref DEVPROPKEY propertyKey,
        out uint propertyType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize, uint flags);

    [DllImport("setupapi.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
}
