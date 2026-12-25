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
    public sealed record Item(string Key, string Kind, string Name, string? Path);

    public static IEnumerable<Item> Items(IEnumerable<StartupEntry> startup, IEnumerable<AgentService> services)
    {
        foreach (var e in startup)
            yield return new Item($"{e.Source}|{e.Name}|{e.TargetPath ?? e.Command}".ToLowerInvariant(), e.SourceDisplay, e.Name, e.TargetPath);
        foreach (var s in services)
            yield return new Item($"svc|{s.Name}|{s.ExePath}".ToLowerInvariant(), "Service", s.DisplayName, s.ExePath);
    }

    /// <returns>The items not in the remembered set (empty the first time, when there is nothing to compare with).</returns>
    public static List<Item> NewSince(IReadOnlyCollection<string>? known, IEnumerable<Item> now) =>
        known is null ? [] : now.Where(i => !known.Contains(i.Key)).GroupBy(i => i.Key).Select(g => g.First()).ToList();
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
