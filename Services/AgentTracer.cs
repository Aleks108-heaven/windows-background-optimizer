using System.IO;
using BgOptimizer.Models;

namespace BgOptimizer.Services;

/// <summary>A Windows service as the agent view needs it: which process it is, how it starts, and whether Windows restarts it.</summary>
/// <param name="CommandLine">The service's full command (PathName), arguments included.</param>
/// <param name="ServiceDll">For a service hosted in svchost, the DLL it really runs; null otherwise.</param>
internal sealed record AgentService(string Name, string DisplayName, int Pid, string? ExePath, string State, string StartMode, bool AutoRestart,
    string? CommandLine = null, string? ServiceDll = null)
{
    public bool IsRunning => string.Equals(State, "Running", StringComparison.OrdinalIgnoreCase);
    public bool IsAutomatic => StartMode.StartsWith("Auto", StringComparison.OrdinalIgnoreCase);
    public bool IsDisabled => string.Equals(StartMode, "Disabled", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A process as the agent view needs it, copied out of the grid so a worker thread never reads a live row.</summary>
internal sealed record AgentProcess(int Pid, int ParentPid, string Name, string? ImagePath, DateTime StartTime);

/// <summary>Everything found that can keep a program running or bring it back.</summary>
/// <param name="Parents">Who started it, nearest first, up to the first Windows process.</param>
/// <param name="Services">Services that host it, started it, or belong to the same program folder.</param>
/// <param name="Startup">Startup entries and scheduled tasks that run something from the same program folder.</param>
/// <param name="Family">The program's own running processes (same name or same folder), itself included.</param>
internal sealed record AgentTrace(AgentProcess Target, IReadOnlyList<AgentProcess> Parents, IReadOnlyList<AgentService> Services,
    IReadOnlyList<StartupEntry> Startup, IReadOnlyList<AgentProcess> Family);

/// <summary>
/// Answers "I end this program and it comes back: who starts it?". Works from facts, not from a list of program names,
/// so it covers any vendor: the process IDs of services, the parent chain, and the folder the program is installed in
/// (a program and the agent that restarts it are nearly always installed together). Pure, so it is tested without
/// touching any real program.
/// </summary>
internal static class AgentTracer
{
    private const int MaxParents = 8;

    public static AgentTrace Trace(AgentProcess target, IReadOnlyList<AgentProcess> processes,
        IReadOnlyList<AgentService> services, IReadOnlyList<StartupEntry> startup)
    {
        var parents = Parents(target, processes);
        var folder = ProgramFolder(target.ImagePath);

        var chainPids = parents.Select(p => p.Pid).Append(target.Pid).ToHashSet();
        var foundServices = services
            .Where(s => (s.Pid > 0 && chainPids.Contains(s.Pid)) || SameProgram(folder, s.ExePath))
            .OrderByDescending(s => s.Pid > 0 && chainPids.Contains(s.Pid)).ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var foundStartup = startup.Where(e => SameProgram(folder, e.TargetPath)).ToList();

        var family = processes
            .Where(p => p.Pid == target.Pid || SameProgram(folder, p.ImagePath)
                        || (p.ImagePath is not null && string.Equals(p.ImagePath, target.ImagePath, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Pid)
            .ToList();

        return new AgentTrace(target, parents, foundServices, foundStartup, family);
    }

    /// <summary>
    /// Up the parent chain, stopping at the first Windows process (services, svchost, explorer: they start everything, so
    /// naming them explains nothing) and at a "parent" younger than its child, which is a stranger with a reused ID.
    /// </summary>
    internal static IReadOnlyList<AgentProcess> Parents(AgentProcess target, IReadOnlyList<AgentProcess> processes)
    {
        var byPid = new Dictionary<int, AgentProcess>(processes.Count);
        foreach (var p in processes) byPid[p.Pid] = p;

        var chain = new List<AgentProcess>();
        var current = target;
        while (chain.Count < MaxParents && current.ParentPid > 4 && byPid.TryGetValue(current.ParentPid, out var parent))
        {
            if (parent.StartTime != default && current.StartTime != default && parent.StartTime > current.StartTime) break;
            // A Windows process ends the chain (it starts everything), unless it is a look-alike: then it is the suspect.
            if ((ProtectedItems.IsProcessProtected(parent.Name) && LookAlike.TrustName(parent.Pid, parent.StartTime))
                || parent.Pid == target.Pid || chain.Any(c => c.Pid == parent.Pid)) break;
            chain.Add(parent);
            current = parent;
        }
        return chain;
    }

    /// <summary>
    /// The program that really keeps this process alive. A helper of a multi-process program (a browser's or WebView2's
    /// renderer, GPU or utility process) is restarted by its own main process, so the main process is the program. And
    /// WebView2 is a browser engine that other apps embed (WhatsApp, Windows Search, Teams): the app that hosts it starts it
    /// again whenever it ends, so for WebView2 the host app is the program to act on.
    /// </summary>
    /// <param name="whyKey">Null when the process is the program itself; otherwise the explanation shown above the trace.</param>
    internal static AgentProcess RealProgram(AgentProcess target, IReadOnlyList<AgentProcess> processes, out string? whyKey)
    {
        whyKey = null;
        var parents = Parents(target, processes);
        var program = target;
        var i = 0;
        while (i < parents.Count && string.Equals(parents[i].Name, target.Name, StringComparison.OrdinalIgnoreCase))
            program = parents[i++];
        if (program != target) whyKey = "Ag_WhyMain";
        if (string.Equals(target.Name, ProcessFamilies.WebView2, StringComparison.OrdinalIgnoreCase) && i < parents.Count)
        {
            program = parents[i];
            whyKey = "Ag_WhyWebView";
        }
        return program;
    }

    /// <summary>
    /// Who started whom, as lines to read top-down: the parents, the program itself (●) and the processes it started, those
    /// of one name counted together ("msedgewebview2 ×5"), two levels deep.
    /// </summary>
    internal static List<string> Tree(AgentProcess target, IReadOnlyList<AgentProcess> processes)
    {
        var lines = new List<string>();
        var parents = Parents(target, processes);
        var depth = 0;
        foreach (var p in parents.AsEnumerable().Reverse())
            lines.Add(Indent(depth++) + $"{p.Name}  (PID {p.Pid})");
        lines.Add(Indent(depth) + $"● {target.Name}  (PID {target.Pid})");
        AddChildren(target, processes, depth + 1, 2, lines);
        return lines;
    }

    private static void AddChildren(AgentProcess parent, IReadOnlyList<AgentProcess> processes, int depth, int levels, List<string> lines)
    {
        if (levels == 0) return;
        var children = processes.Where(c => c.ParentPid == parent.Pid && c.Pid != parent.Pid
                && (c.StartTime == default || parent.StartTime == default || c.StartTime >= parent.StartTime))
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var group in children.Take(12))
        {
            lines.Add(Indent(depth) + (group.Count() > 1 ? $"{group.Key} ×{group.Count()}" : $"{group.Key}  (PID {group.First().Pid})"));
            foreach (var child in group.Take(3)) AddChildren(child, processes, depth + 1, levels - 1, lines);
        }
        if (children.Count > 12) lines.Add(Indent(depth) + "…");
    }

    private static string Indent(int depth) => depth == 0 ? "" : new string(' ', (depth - 1) * 4) + "└─ ";

    /// <summary>
    /// The folder a program is installed in, or null when its folder is shared by unrelated programs (Windows itself,
    /// Program Files, a drive root, Downloads, ...), where "same folder" would mean nothing.
    /// </summary>
    internal static string? ProgramFolder(string? imagePath)
    {
        if (Normalize(imagePath) is not { } path || StartupSafety.IsInsideWindows(path)) return null;
        var folder = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(folder) || folder.Length <= 3) return null;
        return SharedFolders.Value.Contains(folder) ? null : folder;
    }

    /// <summary>
    /// Same install folder, or one inside the other (an agent often sits in a subfolder of its program), but never when the
    /// outer one is a vendor's top folder (C:\Program Files\ASUS): everything that vendor installed sits under it, and
    /// "Stop now" would then reach the services that run the keyboard and touchpad.
    /// </summary>
    internal static bool SameProgram(string? folder, string? otherPath)
    {
        if (folder is null || ProgramFolder(otherPath) is not { } other) return false;
        if (string.Equals(folder, other, StringComparison.OrdinalIgnoreCase)) return true;
        if (PathProbe.IsUnder(other, folder)) return !IsVendorRoot(folder);
        if (PathProbe.IsUnder(folder, other)) return !IsVendorRoot(other);
        return false;
    }

    /// <summary>A folder directly inside a shared one (Program Files, ProgramData, AppData, ...).</summary>
    internal static bool IsVendorRoot(string folder)
    {
        var parent = Path.GetDirectoryName(folder.TrimEnd('\\'));
        return parent is null || SharedFolders.Value.Contains(parent.TrimEnd('\\'));
    }

    // Text only: the path may come from a task or the registry, so it is tidied ("CNext\\cncmd.exe") but never opened.
    private static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CommandPath.IsDrivePath(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try { return Path.GetFullPath(path); } catch { return null; }
    }

    private static readonly Lazy<HashSet<string>> SharedFolders = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? folder) { if (!string.IsNullOrEmpty(folder)) set.Add(folder.TrimEnd('\\')); }

        foreach (var id in new[]
                 {
                     Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86,
                     Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.ApplicationData,
                     Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.UserProfile,
                     Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments,
                 })
            Add(Environment.GetFolderPath(id));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps"));
        Add(Path.GetTempPath());
        return set;
    });

    /// <summary>
    /// Why this process must not be ended or kept from starting (a message key), or null when it may be. Stricter than
    /// "Kill Selected", because these actions also reach processes the user did not pick by hand.
    /// </summary>
    internal static string? BlockReason(string processName, string? imagePath)
    {
        // Protected by name only when the file is where that name belongs; a look-alike is not shielded by the name it took.
        var genuineWindowsName = ProtectedItems.IsProcessProtected(processName)
            && (imagePath is null || LookAlike.Check(processName, imagePath, SignatureCheck.Verify) is null);
        if (genuineWindowsName
            || StartupSafety.Evaluate(processName, imagePath) != StartupLock.None
            || LookAlike.IsDefenderPlace(imagePath))
            return "Msg_AgentProtected";
        return ProtectedItems.NeverTouchMessageKey(processName);
    }

    internal static string? BlockReason(AgentService service)
    {
        if (ProtectedItems.IsServiceProtected(service.Name)) return "Msg_AgentProtected";
        // A service whose program is unknown cannot be judged, so it is left alone.
        if (service.ExePath is null) return "Msg_AgentProtected";
        return BlockReason(Path.GetFileNameWithoutExtension(service.ExePath), service.ExePath);
    }


    /// <summary>
    /// The start type that keeps a service from coming back: Automatic becomes Manual (gentle: it can still be started
    /// when needed), but one that is already Manual and runs anyway is being started by its own program (CCleaner's is),
    /// so only Disabled helps. Null when there is nothing to change.
    /// </summary>
    internal static string? CalmerStartMode(AgentService service) =>
        service.IsDisabled ? null
        : service.IsAutomatic ? "Manual"
        : service.IsRunning ? "Disabled"
        : null;

    /// <summary>
    /// Whether Windows restarts the service after its process ends unexpectedly (which is what ending it in Task Manager
    /// is), read from the service's FailureActions registry value: four 32-bit numbers and a pointer, then pairs of
    /// (action type, delay), where type 1 is "restart the service".
    /// </summary>
    internal static bool RestartsAfterFailure(byte[]? failureActions)
    {
        const int header = 20, pair = 8;
        if (failureActions is null || failureActions.Length < header + pair) return false;
        var count = Math.Min(BitConverter.ToUInt32(failureActions, 12), (uint)((failureActions.Length - header) / pair));
        for (var i = 0; i < count; i++)
            if (BitConverter.ToInt32(failureActions, header + i * pair) == 1) return true;
        return false;
    }
}
