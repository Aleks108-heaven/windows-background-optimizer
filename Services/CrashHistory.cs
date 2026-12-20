using System.Diagnostics.Eventing.Reader;

namespace BgOptimizer.Services;

/// <summary>How often one program crashed (Application Error) or stopped responding (Application Hang).</summary>
public sealed record CrashGroup(string App, int Crashes, int Hangs, DateTime Last)
{
    public int Total => Crashes + Hangs;
}

/// <summary>
/// Programs that crashed or hung recently, from the Windows Application log (the same events Reliability Monitor
/// shows). Read only when asked (Overview refresh, report), never on the 5-second tick: the query takes a moment.
/// </summary>
internal static class CrashHistory
{
    public const int DefaultDays = 7;

    public static List<CrashGroup> Read(int days = DefaultDays, int maxEvents = 2000)
    {
        var events = new List<(string App, bool Hang, DateTime Time)>();
        try
        {
            var ms = (long)TimeSpan.FromDays(days).TotalMilliseconds;
            var query = new EventLogQuery("Application", PathType.LogName,
                $"*[System[Provider[@Name='Application Error' or @Name='Application Hang'] and (EventID=1000 or EventID=1002) and TimeCreated[timediff(@SystemTime) <= {ms}]]]")
            { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            for (var i = 0; i < maxEvents; i++)
            {
                using var record = reader.ReadEvent();
                if (record is null) break;
                if (record.Properties.Count == 0 || record.Properties[0].Value is not string app || string.IsNullOrWhiteSpace(app)) continue;
                events.Add((app, record.Id == 1002, record.TimeCreated ?? DateTime.MinValue));
            }
        }
        catch { /* no access to the log, or the query failed: report what was read */ }
        return Summarize(events);
    }

    /// <summary>One line per program, most crashes and hangs first.</summary>
    internal static List<CrashGroup> Summarize(IEnumerable<(string App, bool Hang, DateTime Time)> events) =>
        events
            .GroupBy(e => e.App.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new CrashGroup(g.Key, g.Count(e => !e.Hang), g.Count(e => e.Hang), g.Max(e => e.Time)))
            .OrderByDescending(g => g.Total)
            .ThenByDescending(g => g.Last)
            .ToList();
}
