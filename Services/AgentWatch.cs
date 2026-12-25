using System.IO;
using System.Text.Json;
using BgOptimizer.Models;

namespace BgOptimizer.Services;

/// <summary>
/// Notices a new startup entry, scheduled task or service: the way a program, wanted or not, makes sure it runs again.
/// The first run remembers what is there; every later check reports what was added since, once, with what Windows says
/// about its signature. What is remembered is kept in the administrator-only store (see LockStore), so a program running
/// as the user cannot add itself to the "already known" list. Comparison is pure, so it is tested without the real system.
/// </summary>
internal static class AgentWatch
{
    /// <param name="Path">The file whose signature says who made it; null when the entry runs a script or DLL host (then the host's
    /// Windows signature would say nothing about what it runs).</param>
    /// <param name="Command">What it really runs, arguments included, for the log.</param>
    /// <param name="AlwaysReport">A file too big to fingerprint: its remembered key proves nothing, so it is reported at every check.</param>
    public sealed record Item(string Key, string Kind, string Name, string? Path, string Command, bool AlwaysReport = false);

    /// <summary>Marks keys of this format, so a list remembered by an older format is replaced quietly instead of reported.</summary>
    public const string Version = "v3|";

    // Programs that run whatever their arguments say: their own signature is Microsoft's whatever they run.
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "cmd", "wscript", "cscript", "mshta", "rundll32", "regsvr32", "conhost", "msiexec", "wmic", "node", "python", "pythonw",
    };

    public static bool IsHost(string? path) => path is not null && Hosts.Contains(System.IO.Path.GetFileNameWithoutExtension(path));

    public static IEnumerable<Item> Items(IEnumerable<StartupEntry> startup, IEnumerable<AgentService> services)
    {
        foreach (var e in startup)
        {
            // The whole command (a Run value's arguments, a task's arguments), so changing what an existing entry runs is new too.
            var command = e.Source == StartupSource.ScheduledTask ? e.Arguments ?? e.TargetPath ?? e.Command : $"{e.Command} {e.Arguments}".Trim();
            // A task with more than one action (or a COM handler) runs more than the file whose signature could be shown.
            var several = e.Source == StartupSource.ScheduledTask && e.ActionCount != 1;
            var tooLarge = e.Arguments?.StartsWith(StartupManager.TooLargeMarker, StringComparison.Ordinal) ?? false;
            yield return new Item(Key($"{e.Source}|{e.Name}|{command}|{e.TargetPath}"), e.SourceDisplay, e.Name,
                IsHost(e.TargetPath) || several || tooLarge ? null : e.TargetPath, command, tooLarge);
        }
        foreach (var s in services)
        {
            var command = s.CommandLine ?? s.ExePath ?? "";
            // Only the real svchost (in Windows' folder) is a shared host whose DLL is what matters; any other file named so is judged itself.
            var isSvchost = s.ExePath is not null && string.Equals(System.IO.Path.GetFileName(s.ExePath), "svchost.exe", StringComparison.OrdinalIgnoreCase)
                            && LookAlike.IsInWindowsPlace(s.ExePath);
            yield return new Item(Key($"svc|{s.Name}|{command}|{s.ServiceDll}"), "Service", s.DisplayName,
                isSvchost ? s.ServiceDll : IsHost(s.ExePath) ? null : s.ExePath,
                s.ServiceDll is null ? command : $"{command} → {s.ServiceDll}");
        }
    }

    /// <summary>
    /// Only a hash is remembered: the registry key is readable by every user, and a command line can hold a password or token.
    /// </summary>
    internal static string Key(string material) =>
        Version + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material.ToLowerInvariant())));

    /// <returns>The items not in the remembered set: none the first time, or when the set is from an older format.</returns>
    public static List<Item> NewSince(IReadOnlyCollection<string>? known, IEnumerable<Item> now) =>
        !IsCurrent(known) ? [] : now.Where(i => i.AlwaysReport || !known!.Contains(i.Key)).GroupBy(i => i.Key).Select(g => g.First()).ToList();

    public static bool IsCurrent(IReadOnlyCollection<string>? known) => known is not null && known.Any(k => k.StartsWith(Version, StringComparison.Ordinal));
}

/// <summary>
/// Remembers, for 7 days, which programs came back after being ended here and who started them, so a program that keeps
/// coming back is named with a suggestion instead of one line each time. Kept next to the action log; it is only used for
/// advice, so a hand-edited file can at worst change a suggestion.
/// </summary>
internal sealed class ReturnHistory
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    public const int Often = 3;

    public sealed record Entry(string Name, string? Starter, DateTime Utc);

    private readonly string _path;
    private List<Entry> _entries;

    public ReturnHistory(string? path = null)
    {
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BgOptimizer", "returns.json");
        _entries = Load(_path);
    }

    /// <summary>The returns of the last 7 days.</summary>
    public IReadOnlyList<Entry> Recent(DateTime utcNow) => _entries.Where(e => utcNow - e.Utc <= Keep).ToList();

    /// <summary>Records a return and says how many times this program came back within 7 days, this one included.</summary>
    public int Add(string name, string? starter, DateTime utcNow)
    {
        _entries = _entries.Where(e => utcNow - e.Utc <= Keep && e.Utc <= utcNow.AddMinutes(1)).TakeLast(500).ToList();
        _entries.Add(new Entry(name, starter, utcNow));
        Save();
        return _entries.Count(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static List<Entry> Load(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024) return [];
            return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path))?
                .Where(e => !string.IsNullOrEmpty(e.Name) && e.Name.Length <= 128).ToList() ?? [];
        }
        catch { return []; } // unreadable or hand-edited: start afresh
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            SafeAppData.WriteAllText(_path, JsonSerializer.Serialize(_entries));
        }
        catch { /* advice only: a failed save loses nothing that matters */ }
    }
}
