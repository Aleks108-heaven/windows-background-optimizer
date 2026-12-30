using System.Runtime.InteropServices;

namespace BgOptimizer.Services;

/// <summary>Sends one file to the Recycle Bin through the shell, so it can be restored from there.</summary>
internal static class RecycleBin
{
    private const uint Delete = 3;

    // ALLOWUNDO is the Recycle Bin. WANTNUKEWARNING makes Windows ask before it would delete for good instead (a file
    // too large for the bin, or a bin that is switched off), even though ordinary confirmations are off.
    private const ushort Flags = 0x0004 /* SILENT */ | 0x0010 /* NOCONFIRMATION */ | 0x0040 /* ALLOWUNDO */
                                 | 0x0400 /* NOERRORUI */ | 0x4000 /* WANTNUKEWARNING */;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileOperation
    {
        public IntPtr Window;
        public uint Function;
        public IntPtr From;
        public IntPtr To;
        public ushort Flags;
        public int Aborted;
        public IntPtr NameMappings;
        public IntPtr ProgressTitle;
    }

    public static bool Send(string path)
    {
        // The list of names ends with an extra zero.
        var from = Marshal.StringToHGlobalUni(path + "\0");
        try
        {
            var operation = new FileOperation { Function = Delete, From = from, Flags = Flags };
            return SHFileOperationW(ref operation) == 0 && operation.Aborted == 0;
        }
        finally { Marshal.FreeHGlobal(from); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHFileOperationW(ref FileOperation operation);
}
