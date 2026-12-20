using System.Text;
using BgOptimizer.Localization;

namespace BgOptimizer.Services;

/// <summary>
/// The "Copy report" text: what the Overview shows, as plain text to paste into a message, a ticket or a note for a
/// later comparison. Only what the app measured, labelled; no user name, no file paths, no command lines.
/// </summary>
internal static class SystemReport
{
    public sealed record Input(
        DateTime Now,
        string AppVersion,
        string OsVersion,
        int ProcessorCount,
        TimeSpan Uptime,
        MemoryDetails? Memory,
        (DateTime Taken, MemoryDetails Memory)? Baseline,
        VerdictLine Status,
        IReadOnlyList<VerdictLine> Verdict,
        IReadOnlyList<ProcessFamily> Families,
        IReadOnlyList<CrashGroup> Crashes,
        IReadOnlyList<Spike>? Spikes = null,
        int CrashDays = CrashHistory.DefaultDays,
        int MaxFamilies = 15);

    public static string Build(Input i)
    {
        var L = Loc.Instance;
        var sb = new StringBuilder();
        sb.AppendLine($"{L["AppTitle"]} {i.AppVersion} — {L["Rep_Title"]}");
        sb.AppendLine($"{i.Now:yyyy-MM-dd HH:mm}  ·  {i.OsVersion}  ·  {L.Format("Rep_Cpus", i.ProcessorCount)}  ·  {L.Format("Rep_Uptime", FormatUptime(i.Uptime))}");
        sb.AppendLine();

        sb.AppendLine($"[{L["Ov_Status"]}] {i.Status.Text}");
        sb.AppendLine();

        sb.AppendLine($"[{L["Ov_Verdict"]}] {L[HealthVerdict.HeadlineKey(HealthVerdict.Overall(i.Verdict))]}");
        foreach (var line in i.Verdict) sb.AppendLine($"  {line.Glyph} {line.Text}");
        sb.AppendLine();

        if (i.Memory is { } m)
        {
            sb.AppendLine($"[{L["Ov_Memory"]}]");
            sb.AppendLine($"  {L["Ov_MemAvailable"]}: {HealthVerdict.Gb(m.AvailableBytes)} / {HealthVerdict.Gb(m.TotalBytes)} GB ({m.AvailablePercent:F0}%)");
            sb.AppendLine($"  {L["Ov_MemCommit"]}: {HealthVerdict.Gb(m.CommitBytes)} / {HealthVerdict.Gb(m.CommitLimitBytes)} GB ({m.CommitPercent:F0}%)");
            sb.AppendLine($"  {L["Ov_MemCache"]}: {HealthVerdict.Gb(m.CacheBytes)} GB");
            sb.AppendLine($"  {L["Ov_MemCounts"]}: {m.ProcessCount} / {m.HandleCount:N0}");
            if (i.Baseline is { } b)
            {
                var effect = MemoryEffect.Between(b.Memory, m);
                sb.AppendLine($"  {L.Format("Ov_SinceBaseline", b.Taken.ToString("HH:mm"))}: {L.Format("Ov_BaselineDelta", MemoryEffect.Mb(effect.AvailableDeltaBytes), MemoryEffect.Mb(effect.CommitDeltaBytes))}");
            }
            sb.AppendLine();
        }

        sb.AppendLine($"[{L["Ov_Families"]}] {L["Ov_FamiliesNote"]}");
        foreach (var f in i.Families.Take(i.MaxFamilies))
        {
            var note = f.NoteKey is null ? "" : $"  — {L[f.NoteKey]}";
            var game = f.IsGame ? $"  [{L["Ov_GameTag"]}]" : "";
            sb.AppendLine($"  {f.Display} ×{f.Count}: {f.MemoryBytes / 1024.0 / 1024.0:F0} MB, CPU {f.CpuPercent:F1}%{game}{note}");
        }
        sb.AppendLine();

        if (i.Spikes is { Count: > 0 } spikes)
        {
            sb.AppendLine($"[{L["Ov_Spikes"]}]");
            foreach (var s in spikes) sb.AppendLine($"  {SpikeText(s)}");
            sb.AppendLine();
        }

        sb.AppendLine($"[{L.Format("Ov_Crashes", i.CrashDays)}]");
        if (i.Crashes.Count == 0) sb.AppendLine($"  {L["Ov_CrashesNone"]}");
        foreach (var c in i.Crashes.Take(10))
            sb.AppendLine($"  {c.App}: {L.Format("Ov_CrashLine", c.Crashes, c.Hangs, c.Last.ToString("yyyy-MM-dd HH:mm"))}");

        return sb.ToString();
    }

    internal static string SpikeText(Spike s) => s.IsMemory
        ? Loc.Instance.Format("Ov_SpikeMem", s.Time.ToString("HH:mm"), Math.Round(s.SystemValue), s.Culprit, HealthVerdict.Gb(s.CulpritBytes))
        : Loc.Instance.Format("Ov_SpikeCpu", s.Time.ToString("HH:mm"), Math.Round(s.SystemValue), s.Culprit, Math.Round(s.CulpritCpu));

    internal static string FormatUptime(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : $"{t.Hours}h {t.Minutes}m";
}
