using BgOptimizer.Models;

namespace BgOptimizer.Services;

/// <summary>One program as the user thinks of it: all its processes together (a browser is dozens).</summary>
/// <param name="Owner">For WebView2: the app that hosts it (WebView2 is a browser engine other apps embed); otherwise null.</param>
/// <param name="NoteKey">A translation key with a short note about this program (see <see cref="VendorNotes"/>), or null.</param>
public sealed record ProcessFamily(string Name, string? Owner, int Count, long MemoryBytes, double CpuPercent, bool IsGame, string? NoteKey)
{
    public string Display => Owner is null ? Name : $"{Name} → {Owner}";
    public string MemoryDisplay => (MemoryBytes / 1024.0 / 1024.0).ToString("#,0", Localization.Loc.Culture) + " MB";
    public string CpuDisplay => CpuPercent.ToString("0.0", Localization.Loc.Culture) + " %";
    public string NoteText =>
        (IsGame ? Localization.Loc.Instance["Ov_GameTag"] + (NoteKey is null ? "" : " · ") : "")
        + (NoteKey is null ? "" : Localization.Loc.Instance[NoteKey]);
}

/// <summary>
/// Groups the process list by program and, for WebView2, by the app that owns it. "msedgewebview2 x19, 3 GB" says
/// nothing; "msedgewebview2 → mantra-player x6, 1.7 GB, 9% CPU" says which app to close. Memory is the working set,
/// which counts pages shared between processes once per process, so a family's total can overstate it; the Overview
/// says so. Pure, so it is tested without running processes.
/// </summary>
internal static class ProcessFamilies
{
    public const string WebView2 = "msedgewebview2";

    /// <summary>
    /// The app a WebView2 process belongs to: up the parent chain past other WebView2 processes to the first other
    /// program, as long as each parent started before its child (a reused parent ID would point at a stranger).
    /// </summary>
    public static string? WebView2Owner(ProcessEntry p, IReadOnlyDictionary<int, ProcessEntry> byPid)
    {
        var current = p;
        for (var hop = 0; hop < 8; hop++)
        {
            if (current.ParentPid <= 0 || !byPid.TryGetValue(current.ParentPid, out var parent)) return null;
            if (parent.StartTime != default && current.StartTime != default && parent.StartTime > current.StartTime) return null;
            if (!string.Equals(parent.Name, WebView2, StringComparison.OrdinalIgnoreCase)) return parent.Name;
            current = parent;
        }
        return null;
    }

    public static List<ProcessFamily> Group(IReadOnlyList<ProcessEntry> processes)
    {
        var byPid = new Dictionary<int, ProcessEntry>(processes.Count);
        foreach (var p in processes) byPid[p.Pid] = p;

        var groups = new Dictionary<(string Name, string? Owner), (int Count, long Bytes, double Cpu, bool Game)>();
        foreach (var p in processes)
        {
            if (p.Pid == 0) continue; // the Idle "process" is not a program
            var owner = string.Equals(p.Name, WebView2, StringComparison.OrdinalIgnoreCase) ? WebView2Owner(p, byPid) : null;
            var key = (p.Name, owner);
            var g = groups.GetValueOrDefault(key);
            groups[key] = (g.Count + 1, g.Bytes + p.MemoryBytes, g.Cpu + (p.CpuKnown ? p.CpuPercent : 0), g.Game || p.IsGame);
        }

        return groups
            .Select(kv => new ProcessFamily(kv.Key.Name, kv.Key.Owner, kv.Value.Count, kv.Value.Bytes, Math.Round(kv.Value.Cpu, 1),
                kv.Value.Game, VendorNotes.NoteKey(kv.Key.Name)))
            .OrderByDescending(f => f.MemoryBytes)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

/// <summary>
/// Short, plain notes for programs people ask about: which ASUS helpers carry laptop features (keep) and which only
/// collect data (worth checking), plus the protected game and browser-engine helpers. A note is a hint, never a
/// verdict: the name alone does not prove what a program does on this laptop.
/// </summary>
internal static class VendorNotes
{
    private static readonly Dictionary<string, string> Notes = new(StringComparer.OrdinalIgnoreCase)
    {
        // ASUS: hardware features of the laptop (function keys, on-screen display, touchpad, OLED care, switching).
        ["AsusHotkey"] = "Note_AsusKeep", ["AsusOSD"] = "Note_AsusKeep", ["AsusPTPService"] = "Note_AsusKeep",
        ["AsusSwitch"] = "Note_AsusReview", ["AsusOLEDShifter"] = "Note_AsusKeep", ["AsusOptimization"] = "Note_AsusKeep",
        ["AsusOptimizationStartupTask"] = "Note_AsusKeep", ["AsusAppService"] = "Note_AsusKeep",
        // ASUS: surveys, diagnostics and the software store: no laptop feature depends on them.
        ["AsusSurvey"] = "Note_AsusReview", ["AsusSystemAnalysis"] = "Note_AsusReview", ["AsusSystemDiagnosis"] = "Note_AsusReview",
        ["AsusSoftwareManager"] = "Note_AsusReview", ["AsusSoftwareManagerAgent"] = "Note_AsusReview", ["AsusSupportService"] = "Note_AsusReview",
        // Engines and helpers people often mistake for junk.
        ["msedgewebview2"] = "Note_WebView2",
        ["Memory Compression"] = "Note_MemoryCompression",
        ["dwm"] = "Note_Dwm",
    };

    public static string? NoteKey(string processName)
    {
        if (Notes.TryGetValue(processName, out var key)) return key;
        return ProtectedItems.IsGameSupport(processName) ? "Note_GameSupport" : null;
    }
}
