namespace BgOptimizer.Services;

/// <summary>
/// Notices a program that was ended here and started again by itself, so the log can say so and name who did it. Only a
/// program that was ended completely is watched: a browser that still has other processes open replaces a closed helper
/// all the time, and that is not a program coming back. Pure bookkeeping, used from the UI thread only.
/// </summary>
internal sealed class ReturnWatch
{
    /// <summary>Later than this, a new start is more likely the user opening the program than an agent.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    private sealed record Ended(DateTime At, HashSet<int> Pids);
    private readonly Dictionary<string, Ended> _ended = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="name">The program that was ended.</param>
    /// <param name="pids">The process IDs that were ended.</param>
    public void Add(string name, IEnumerable<int> pids, DateTime now)
    {
        var all = pids.ToHashSet();
        if (_ended.TryGetValue(name, out var earlier) && now - earlier.At <= Window) all.UnionWith(earlier.Pids);
        _ended[name] = new Ended(now, all);
    }

    /// <summary>The programs that are back, each reported once.</summary>
    public IReadOnlyList<(AgentProcess Process, TimeSpan After)> Check(IReadOnlyList<AgentProcess> running, DateTime now)
    {
        var back = new List<(AgentProcess, TimeSpan)>();
        foreach (var (name, ended) in _ended.ToList())
        {
            if (now - ended.At > Window) { _ended.Remove(name); continue; }

            var same = running.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            // An instance that was already there before: the program never fully ended, so nothing "came back".
            if (same.Any(p => !ended.Pids.Contains(p.Pid) && p.StartTime != default && p.StartTime < ended.At)) { _ended.Remove(name); continue; }

            // A reused process ID counts as new when its start time says so.
            var fresh = same.FirstOrDefault(p => p.StartTime == default ? !ended.Pids.Contains(p.Pid) : p.StartTime >= ended.At);
            if (fresh is null) continue;
            _ended.Remove(name);
            back.Add((fresh, fresh.StartTime == default ? now - ended.At : fresh.StartTime - ended.At));
        }
        return back;
    }
}
