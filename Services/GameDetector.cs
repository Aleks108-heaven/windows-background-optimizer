using System.Runtime.InteropServices;
using BgOptimizer.Models;

namespace BgOptimizer.Services;

/// <summary>
/// Game mode: while a game runs (or anything is full screen: a game, a film, a presentation) the app makes no automatic
/// change at all and releases what it changed before. A game is held together by more than its own exe (the launcher
/// answering its API calls, the overlay drawing in it, anti-cheat, the graphics-driver software), and Windows itself
/// does not survive well a game that stutters at the wrong moment: the 2026-12 crashes of Euro Truck Simulator 2 on
/// the work laptop line up with the app slowing Steam, its overlay and the Radeon software in the same minute.
///
/// A process counts as a game when its exe is in a game library folder (Steam, Epic, GOG, Xbox, EA, Ubisoft, Riot,
/// Rockstar) or a game launcher started it. The rules are pure, so they are tested without a game.
/// </summary>
internal static class GameDetector
{
    // Folders the stores install games into, matched anywhere in the exe path ("D:\SteamLibrary\steamapps\common\...").
    private static readonly string[] GameFolderMarkers =
    {
        @"\steamapps\common\", @"\Epic Games\", @"\GOG Galaxy\Games\", @"\GOG Games\", @"\XboxGames\",
        @"\EA Games\", @"\Origin Games\", @"\Ubisoft Game Launcher\games\", @"\Riot Games\", @"\Rockstar Games\",
    };

    // Launchers whose direct children are games (their own helpers are excluded by IsGameSupport).
    private static readonly HashSet<string> LauncherNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "EpicGamesLauncher", "GalaxyClient", "EADesktop", "Origin", "UbisoftConnect", "upc",
        "Battle.net", "RiotClientServices", "XboxPcApp", "RockstarService",
    };

    // Redistributable installers that sit in game folders and run for a moment during a first launch: not games.
    private static readonly string[] InstallerFragments = { "vcredist", "vc_redist", "dxsetup", "dotnetfx", "directx", "unins" };

    public static bool IsGamePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var marker in GameFolderMarkers)
            if (path.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool IsLauncher(string processName) => LauncherNames.Contains(processName);

    /// <summary>Whether <paramref name="p"/> is a game, given every running process by PID (for its parent).</summary>
    public static bool IsGame(ProcessEntry p, IReadOnlyDictionary<int, ProcessEntry> byPid)
    {
        if (p.IsProtected || ProtectedItems.IsGameSupport(p.Name) || ProtectedItems.IsInteractive(p.Name)) return false;
        foreach (var fragment in InstallerFragments)
            if (p.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return false;
        if (IsGamePath(p.ImagePath)) return true;

        // Started by a launcher that is still the same process (a parent ID can be reused once the parent exits,
        // so the parent must have started before the child).
        return p.ParentPid > 0 && byPid.TryGetValue(p.ParentPid, out var parent) && IsLauncher(parent.Name)
               && (parent.StartTime == default || p.StartTime == default || parent.StartTime <= p.StartTime);
    }

    /// <summary>Every running game; marks each entry's <see cref="ProcessEntry.IsGame"/> on the way.</summary>
    public static List<ProcessEntry> MarkGames(IReadOnlyList<ProcessEntry> processes)
    {
        var byPid = new Dictionary<int, ProcessEntry>(processes.Count);
        foreach (var p in processes) byPid[p.Pid] = p;
        var games = new List<ProcessEntry>();
        foreach (var p in processes)
        {
            p.IsGame = IsGame(p, byPid);
            if (p.IsGame) games.Add(p);
        }
        return games;
    }

    /// <summary>
    /// Whether the foreground app is full screen: Windows' own answer (a Direct3D full-screen app, a "busy" full-screen
    /// app or presentation mode), or the foreground window covering its whole monitor (borderless games). The desktop
    /// and the taskbar never count.
    /// </summary>
    public static bool IsForegroundFullScreen()
    {
        try
        {
            if (SHQueryUserNotificationState(out var state) == 0
                && state is QUNS_BUSY or QUNS_RUNNING_D3D_FULL_SCREEN or QUNS_PRESENTATION_MODE)
                return true;

            var hWnd = GetForegroundWindow();
            if (hWnd == IntPtr.Zero || hWnd == GetShellWindow() || hWnd == GetDesktopWindow()) return false;
            var cls = new System.Text.StringBuilder(64);
            GetClassNameW(hWnd, cls, cls.Capacity);
            if (cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
            // A maximized window with a title bar also covers the monitor when the taskbar auto-hides; that is ordinary
            // work, not full screen. Borderless games and full-screen players have no caption.
            if ((GetWindowLongPtrW(hWnd, GWL_STYLE).ToInt64() & WS_CAPTION) == WS_CAPTION) return false;
            if (!GetWindowRect(hWnd, out var window)) return false;
            var monitor = MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref info)) return false;
            return CoversMonitor(window, info.rcMonitor);
        }
        catch { return false; }
    }

    internal static bool CoversMonitor(RECT window, RECT monitor) =>
        window.Left <= monitor.Left && window.Top <= monitor.Top && window.Right >= monitor.Right && window.Bottom >= monitor.Bottom
        && monitor.Right > monitor.Left && monitor.Bottom > monitor.Top;

    private const int QUNS_BUSY = 2, QUNS_RUNNING_D3D_FULL_SCREEN = 3, QUNS_PRESENTATION_MODE = 4;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int GWL_STYLE = -16;
    private const long WS_CAPTION = 0x00C00000;

    [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public uint cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    [DllImport("shell32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
}
