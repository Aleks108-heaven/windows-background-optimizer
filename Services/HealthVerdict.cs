using BgOptimizer.Localization;

namespace BgOptimizer.Services;

public enum HealthLevel { Good, Info, Warn, Bad }

/// <summary>One observation for the Overview: a severity and a translation key with its values.</summary>
public sealed record VerdictLine(HealthLevel Level, string Key, params object[] Args)
{
    public string Text => Loc.Instance.Format(Key, Args);

    /// <summary>A glyph as well as a colour, so the severity is readable without colour.</summary>
    public string Glyph => Level switch { HealthLevel.Good => "✔", HealthLevel.Info => "ℹ", HealthLevel.Warn => "▲", _ => "◆" };
}

/// <summary>
/// The short verdict on the laptop's state: plain observations with the numbers they rest on, each marked good, info,
/// worth checking or needs attention. Never a diagnosis: "eurotrucks2 crashed 17 times in 7 days" is a fact, why it
/// crashed is not something a process list can tell. Pure (the numbers come in), so every rule is tested.
/// </summary>
internal static class HealthVerdict
{
    public sealed record Input(
        MemoryDetails? Memory,
        IReadOnlyList<ProcessFamily> Families,
        IReadOnlyList<CrashGroup> Crashes,
        TimeSpan Uptime,
        string? GameName,
        bool FullScreen,
        int CrashDays = CrashHistory.DefaultDays,
        IReadOnlyList<string>? SecurityOpenKeys = null,
        IReadOnlyList<Spike>? RecentSpikes = null);

    public const double RamLowPercent = 10, RamTightPercent = 20;
    public const double CommitHighPercent = 90, CommitTightPercent = 80;
    public const double BigFamilyShare = 0.25;
    public const double BusyFamilyCpuPercent = 20;
    public const int CrashesWorthMentioning = 3;
    public const int UptimeDaysWorthMentioning = 7;
    /// <summary>Explorer this big has usually grown over days of use (thumbnails, shell extensions); only a restart gives it back.</summary>
    public const long ExplorerBigBytes = 600L * 1024 * 1024;

    public static List<VerdictLine> Evaluate(Input input)
    {
        var lines = new List<VerdictLine>();

        if (input.GameName is { } game)
            lines.Add(new VerdictLine(HealthLevel.Info, "Verdict_GameMode", game));
        else if (input.FullScreen)
            lines.Add(new VerdictLine(HealthLevel.Info, "Verdict_FullScreen"));

        if (input.Memory is { } m && m.TotalBytes > 0)
        {
            var available = Gb(m.AvailableBytes);
            var total = Gb(m.TotalBytes);
            lines.Add(m.AvailablePercent < RamLowPercent ? new VerdictLine(HealthLevel.Bad, "Verdict_RamLow", available, total)
                : m.AvailablePercent < RamTightPercent ? new VerdictLine(HealthLevel.Warn, "Verdict_RamLow", available, total)
                : new VerdictLine(HealthLevel.Good, "Verdict_RamOk", available, total));

            if (m.CommitLimitBytes > 0)
            {
                var commitArgs = new object[] { Gb(m.CommitBytes), Gb(m.CommitLimitBytes), Math.Round(m.CommitPercent) };
                lines.Add(m.CommitPercent > CommitHighPercent ? new VerdictLine(HealthLevel.Bad, "Verdict_CommitHigh", commitArgs)
                    : m.CommitPercent > CommitTightPercent ? new VerdictLine(HealthLevel.Warn, "Verdict_CommitHigh", commitArgs)
                    : new VerdictLine(HealthLevel.Good, "Verdict_CommitOk", commitArgs));
            }

            if (input.Families.Where(f => f.Name != "Memory Compression").MaxBy(f => f.MemoryBytes) is { } biggest)
                lines.Add(biggest.MemoryBytes > m.TotalBytes * BigFamilyShare
                    ? new VerdictLine(HealthLevel.Warn, "Verdict_BigFamily", biggest.Display, Gb(biggest.MemoryBytes), biggest.Count)
                    : new VerdictLine(HealthLevel.Info, "Verdict_TopFamily", biggest.Display, Gb(biggest.MemoryBytes), biggest.Count));
        }

        if (input.Families.FirstOrDefault(f => string.Equals(f.Name, "explorer", StringComparison.OrdinalIgnoreCase)) is { } explorer
            && explorer.MemoryBytes >= ExplorerBigBytes)
            lines.Add(new VerdictLine(HealthLevel.Warn, "Verdict_ExplorerBig", Gb(explorer.MemoryBytes)));

        if (input.RecentSpikes is { Count: > 0 } spikes)
        {
            var cause = spikes.GroupBy(s => s.Culprit).OrderByDescending(g => g.Count()).First().Key;
            lines.Add(new VerdictLine(HealthLevel.Info, "Verdict_Spikes", spikes.Count, cause));
        }

        foreach (var busy in input.Families.Where(f => !f.IsGame && f.CpuPercent >= BusyFamilyCpuPercent).OrderByDescending(f => f.CpuPercent).Take(2))
            lines.Add(new VerdictLine(HealthLevel.Warn, "Verdict_BusyFamily", busy.Display, Math.Round(busy.CpuPercent)));

        foreach (var crash in input.Crashes.Where(c => c.Total >= CrashesWorthMentioning).Take(3))
            lines.Add(new VerdictLine(HealthLevel.Warn, "Verdict_Crashes", crash.App, crash.Crashes, crash.Hangs, input.CrashDays));

        // Only what this PC still lacks (see SecurityPosture); null until the Security state has been read once.
        if (input.SecurityOpenKeys is { } open)
            lines.Add(open.Count == 0
                ? new VerdictLine(HealthLevel.Good, "Verdict_SecurityOk")
                : new VerdictLine(HealthLevel.Warn, "Verdict_SecurityOpen", string.Join(", ", open.Select(k => Loc.Instance[k]))));

        if (input.Uptime.TotalDays >= UptimeDaysWorthMentioning)
            lines.Add(new VerdictLine(HealthLevel.Info, "Verdict_Uptime", (int)input.Uptime.TotalDays));

        return lines;
    }

    public static HealthLevel Overall(IEnumerable<VerdictLine> lines) =>
        lines.Select(l => l.Level).DefaultIfEmpty(HealthLevel.Good).Max();

    public static string HeadlineKey(HealthLevel overall) => overall switch
    {
        HealthLevel.Bad => "Verdict_HeadBad",
        HealthLevel.Warn => "Verdict_HeadWarn",
        _ => "Verdict_HeadGood",
    };

    internal static string Gb(long bytes) => (bytes / 1024.0 / 1024.0 / 1024.0).ToString("F1", Loc.Culture);
}

/// <summary>
/// What a change did to memory, measured instead of assumed: the available RAM and the commit charge before and after.
/// Also the "since the baseline" figures on the Overview. Positive available = more free RAM.
/// </summary>
public readonly record struct MemoryEffect(long AvailableDeltaBytes, long CommitDeltaBytes)
{
    public static MemoryEffect Between(MemoryDetails before, MemoryDetails after) =>
        new(after.AvailableBytes - before.AvailableBytes, after.CommitBytes - before.CommitBytes);

    public static string Mb(long bytes) => (bytes / 1024.0 / 1024.0).ToString("+#,0;-#,0;0", Loc.Culture);

    /// <summary>"Effect: available RAM +710 MB, commit -12 MB."</summary>
    public string Describe() => Loc.Instance.Format("Msg_Effect", Mb(AvailableDeltaBytes), Mb(CommitDeltaBytes));
}

/// <summary>What the automatic part of the app is doing right now, in one line (status bar and tray tooltip).</summary>
internal static class AutoStatus
{
    public sealed record State(
        bool ViewOnly, bool ByRam, bool ByLoad, string? GameName, bool FullScreen,
        int Throttled, int Suspended, bool Acting, bool LoadCoolingDown, double FreeGb, double ThresholdGb);

    public static VerdictLine Describe(State s)
    {
        if (s.ViewOnly) return new VerdictLine(HealthLevel.Info, "Status_ViewOnly");
        if (!s.ByRam && !s.ByLoad) return new VerdictLine(HealthLevel.Info, "Status_Off");
        if (s.GameName is { } game) return new VerdictLine(HealthLevel.Good, "Status_Game", game);
        if (s.FullScreen) return new VerdictLine(HealthLevel.Good, "Status_FullScreen");
        if (s.Acting || s.Throttled > 0 || s.Suspended > 0)
            return new VerdictLine(HealthLevel.Warn, "Status_Acting", s.Throttled, s.Suspended);
        if (s.ByLoad && s.LoadCoolingDown) return new VerdictLine(HealthLevel.Good, "Status_CoolingDown");
        return s.ByRam
            ? new VerdictLine(HealthLevel.Good, "Status_Watching", s.FreeGb.ToString("F1", Loc.Culture), s.ThresholdGb.ToString("0.#", Loc.Culture))
            : new VerdictLine(HealthLevel.Good, "Status_WatchingLoad");
    }
}
