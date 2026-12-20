using System.Runtime.InteropServices;

namespace BgOptimizer.Services;

public readonly record struct SystemStatsSnapshot(double CpuPercent, long UsedMemoryBytes, long TotalMemoryBytes);

/// <summary>
/// The memory figures Task Manager shows under "Committed" and "Cached", which free RAM alone hides. Commit is every
/// byte programs have been promised (RAM plus page file): when it reaches the limit, programs fail to allocate and
/// crash or hang even with RAM still free, so it is the better warning sign of "memory is full".
/// </summary>
public readonly record struct MemoryDetails(
    long TotalBytes, long AvailableBytes, long CommitBytes, long CommitLimitBytes, long CacheBytes, int ProcessCount, int HandleCount)
{
    public long InUseBytes => Math.Max(0, TotalBytes - AvailableBytes);
    public double AvailablePercent => TotalBytes > 0 ? AvailableBytes * 100.0 / TotalBytes : 0;
    public double CommitPercent => CommitLimitBytes > 0 ? CommitBytes * 100.0 / CommitLimitBytes : 0;
}

/// <summary>
/// System-wide CPU and memory usage via direct kernel32 calls, avoiding the
/// System.Diagnostics.PerformanceCounter package this project otherwise has no
/// need for. CPU% is derived from the idle/kernel/user tick deltas between two
/// calls to GetSystemTimes, so the first Sample() after startup reports 0%.
/// </summary>
public class SystemStats
{
    private (ulong Idle, ulong Kernel, ulong User)? _lastSample;

    public SystemStatsSnapshot Sample()
    {
        double cpuPercent = 0;
        if (GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
        {
            var idle = ToTicks(idleFt);
            var kernel = ToTicks(kernelFt);
            var user = ToTicks(userFt);

            if (_lastSample is { } last)
            {
                var idleDelta = idle - last.Idle;
                var totalDelta = (kernel - last.Kernel) + (user - last.User);
                if (totalDelta > 0)
                    cpuPercent = Math.Clamp((1.0 - (double)idleDelta / totalDelta) * 100, 0, 100);
            }
            _lastSample = (idle, kernel, user);
        }

        long usedBytes = 0, totalBytes = 0;
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref status))
        {
            totalBytes = (long)status.ullTotalPhys;
            usedBytes = totalBytes - (long)status.ullAvailPhys;
        }

        return new SystemStatsSnapshot(cpuPercent, usedBytes, totalBytes);
    }

    /// <summary>RAM, commit and cache in one call (GetPerformanceInfo); null when Windows refuses.</summary>
    public static MemoryDetails? ReadMemoryDetails()
    {
        var info = new PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>() };
        if (!GetPerformanceInfo(ref info, info.cb)) return null;
        var page = (long)info.PageSize;
        return new MemoryDetails(
            TotalBytes: (long)info.PhysicalTotal * page,
            AvailableBytes: (long)info.PhysicalAvailable * page,
            CommitBytes: (long)info.CommitTotal * page,
            CommitLimitBytes: (long)info.CommitLimit * page,
            CacheBytes: (long)info.SystemCache * page,
            ProcessCount: (int)info.ProcessCount,
            HandleCount: (int)info.HandleCount);
    }

    private static ulong ToTicks(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public UIntPtr CommitTotal;
        public UIntPtr CommitLimit;
        public UIntPtr CommitPeak;
        public UIntPtr PhysicalTotal;
        public UIntPtr PhysicalAvailable;
        public UIntPtr SystemCache;
        public UIntPtr KernelTotal;
        public UIntPtr KernelPaged;
        public UIntPtr KernelNonpaged;
        public UIntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("psapi.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetPerformanceInfo(ref PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
