using System.Runtime.InteropServices;

namespace BgOptimizer.Services;

/// <param name="PrivateBytes">Private working set: the RAM only this process uses, the figure Task Manager shows.</param>
/// <param name="CpuTime">Kernel plus user time since the process started.</param>
internal readonly record struct ProcessSample(long PrivateBytes, TimeSpan CpuTime);

/// <summary>
/// One read-only NtQuerySystemInformation(SystemProcessInformation) call: every process at once, protected ones
/// included (Process.TotalProcessorTime is refused for those, so they showed 0 % CPU). <see cref="System.Diagnostics.Process.WorkingSet64"/>
/// counts shared pages in every process that maps them, which made a browser look about twice as big as in Task Manager.
/// </summary>
internal static class ProcessSnapshot
{
    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    // Offsets in SYSTEM_PROCESS_INFORMATION on 64-bit Windows; the app is published for win-x64 only.
    private const int NextEntryOffset = 0, WorkingSetPrivateOffset = 8, UserTimeOffset = 40, KernelTimeOffset = 48, ProcessIdOffset = 80;

    /// <summary>Empty when Windows refuses or on a 32-bit process: the caller then falls back to <see cref="System.Diagnostics.Process"/>.</summary>
    public static IReadOnlyDictionary<int, ProcessSample> Read()
    {
        var result = new Dictionary<int, ProcessSample>();
        if (IntPtr.Size != 8) return result;

        var size = 1 << 20;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out var needed);
                if (status == StatusInfoLengthMismatch)
                {
                    size = Math.Max(size * 2, needed + (64 << 10)); // processes may start between the two calls
                    continue;
                }
                if (status != 0) return result;

                var offset = 0;
                while (true)
                {
                    var entry = IntPtr.Add(buffer, offset);
                    var pid = (int)Marshal.ReadInt64(entry, ProcessIdOffset);
                    // Not 0, the "Idle" entry: its "CPU time" is the time nothing ran, which would show as the busiest process.
                    if (pid != 0) result[pid] = new ProcessSample(
                        Marshal.ReadInt64(entry, WorkingSetPrivateOffset),
                        TimeSpan.FromTicks(Marshal.ReadInt64(entry, UserTimeOffset) + Marshal.ReadInt64(entry, KernelTimeOffset)));
                    var next = Marshal.ReadInt32(entry, NextEntryOffset);
                    if (next <= 0) return result;
                    offset += next;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return result;
    }

    [DllImport("ntdll.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);
}
