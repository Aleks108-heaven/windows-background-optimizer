using System.Reflection;
using System.Windows;
using BgOptimizer.Localization;
using BgOptimizer.Services;

namespace BgOptimizer;

// Overview tab: the short verdict on the laptop, memory with commit and cache, programs grouped (WebView2 by owner),
// recent crashes, a baseline to compare against, and the same as a text report. Only computed while the tab is
// visible (and the crash log at most every ten minutes), so it costs nothing while the window is in the tray.
public partial class MainWindow
{
    private static readonly TimeSpan CrashRefreshEvery = TimeSpan.FromMinutes(10);
    private const int FamiliesShown = 25;

    private List<CrashGroup> _crashes = new();
    private DateTime _crashesReadUtc = DateTime.MinValue;
    private bool _crashReadRunning;
    private (DateTime Taken, MemoryDetails Memory)? _baseline;
    private MemoryDetails? _lastMemory;
    private List<ProcessFamily> _families = new();
    private List<VerdictLine> _verdict = new();
    private readonly SpikeHistory _spikes = new();

    private List<Spike> RecentSpikes() => _spikes.Items.Where(s => DateTime.Now - s.Time <= TimeSpan.FromHours(1)).ToList();

    /// <summary>Called on every refresh: remembers which program made the laptop busy, so a red moment has a name afterwards.</summary>
    private void FeedSpikes()
    {
        var stats = _latestStats;
        if (stats.TotalMemoryBytes <= 0) return;
        var availablePercent = (stats.TotalMemoryBytes - stats.UsedMemoryBytes) * 100.0 / stats.TotalMemoryBytes;
        if (_spikes.Feed(DateTime.Now, stats.CpuPercent, availablePercent, () => ProcessFamilies.Group(_processes)) is { } spike)
            ActionLog.Write("Spike: " + SystemReport.SpikeText(spike));
    }

    private static TimeSpan Uptime => TimeSpan.FromMilliseconds(Environment.TickCount64);

    private static string AppVersion =>
        typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "?";

    private void InitOverview()
    {
        Loc.Instance.PropertyChanged += (_, _) => { if (OverviewTab.IsSelected) PaintOverview(); };
        _ = RefreshCrashesAsync();
        UpdateOverview(force: true);
    }

    /// <summary>Called on every refresh; does the work only when someone can see the tab (or when forced).</summary>
    private void UpdateOverview(bool force = false)
    {
        if (!force && !(IsVisible && OverviewTab.IsSelected)) return;
        _lastMemory = SystemStats.ReadMemoryDetails();
        _families = ProcessFamilies.Group(_processes);
        if (DateTime.UtcNow - _crashesReadUtc > CrashRefreshEvery) _ = RefreshCrashesAsync();
        PaintOverview();
    }

    private HealthVerdict.Input VerdictInput() => new(_lastMemory, _families, _crashes, Uptime, _gameName, _fullScreen, SecurityOpenKeys: _securityOpen, RecentSpikes: RecentSpikes());

    private void PaintOverview()
    {
        var L = Loc.Instance;
        _verdict = HealthVerdict.Evaluate(VerdictInput());
        var overall = HealthVerdict.Overall(_verdict);
        var headline = new VerdictLine(overall, HealthVerdict.HeadlineKey(overall));
        VerdictGlyph.Text = headline.Glyph;
        VerdictGlyph.Foreground = (System.Windows.Media.Brush)FindResource(overall switch
        {
            HealthLevel.Bad => "DangerTextBrush",
            HealthLevel.Warn => "WarnBrush",
            _ => "GoodBrush",
        });
        VerdictHeadline.Text = headline.Text;
        VerdictList.ItemsSource = _verdict;

        if (_lastMemory is { } m)
        {
            MemInUseText.Text = L.Format("Ov_MemInUse", HealthVerdict.Gb(m.InUseBytes), HealthVerdict.Gb(m.TotalBytes), HealthVerdict.Gb(m.AvailableBytes));
            MemInUseBar.Value = 100 - m.AvailablePercent;
            MemInUseBar.Foreground = (System.Windows.Media.Brush)FindResource(m.AvailablePercent < HealthVerdict.RamTightPercent ? "WarnBrush" : "AccentBrush");
            MemCommitText.Text = L.Format("Ov_MemCommitLine", HealthVerdict.Gb(m.CommitBytes), HealthVerdict.Gb(m.CommitLimitBytes), Math.Round(m.CommitPercent));
            MemCommitBar.Value = m.CommitPercent;
            MemCommitBar.Foreground = (System.Windows.Media.Brush)FindResource(m.CommitPercent > HealthVerdict.CommitTightPercent ? "WarnBrush" : "AccentBrush");
            MemCacheText.Text = $"{L["Ov_MemCache"]}: {HealthVerdict.Gb(m.CacheBytes)} GB";
            MemCountsText.Text = L.Format("Ov_MemCountsLine", m.ProcessCount, m.HandleCount.ToString("N0", Loc.Culture), SystemReport.FormatUptime(Uptime));
        }

        if (_baseline is { } b && _lastMemory is { } now)
        {
            var effect = MemoryEffect.Between(b.Memory, now);
            BaselineText.Text = $"{L.Format("Ov_SinceBaseline", b.Taken.ToString("HH:mm"))}: " +
                                L.Format("Ov_BaselineDelta", MemoryEffect.Mb(effect.AvailableDeltaBytes), MemoryEffect.Mb(effect.CommitDeltaBytes));
            BaselineText.Visibility = Visibility.Visible;
        }
        else BaselineText.Visibility = Visibility.Collapsed;

        FamilyList.ItemsSource = _families.Take(FamiliesShown).ToList();

        SpikeList.ItemsSource = _spikes.Items.Select(SystemReport.SpikeText).ToList();
        SpikeNoneText.Visibility = _spikes.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        CrashTitle.Text = L.Format("Ov_Crashes", CrashHistory.DefaultDays);
        CrashList.ItemsSource = _crashes.Take(10)
            .Select(c => new { c.App, Line = L.Format("Ov_CrashLine", c.Crashes, c.Hangs, c.Last.ToString("yyyy-MM-dd HH:mm")) })
            .ToList();
        CrashNoneText.Text = _crashReadRunning && _crashes.Count == 0 ? L["Ov_CrashesReading"] : L["Ov_CrashesNone"];
        CrashNoneText.Visibility = _crashes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshCrashesAsync()
    {
        if (_crashReadRunning) return;
        _crashReadRunning = true;
        _crashesReadUtc = DateTime.UtcNow;
        try { _crashes = await Task.Run(() => CrashHistory.Read()); }
        catch { /* the Overview simply shows no crashes */ }
        finally { _crashReadRunning = false; }
        if (!_closed && OverviewTab.IsSelected) PaintOverview();
    }

    private void OverviewRefresh_Click(object sender, RoutedEventArgs e)
    {
        _crashesReadUtc = DateTime.MinValue; // read the crash log again too
        RefreshProcesses();
        UpdateOverview(force: true);
    }

    // The baseline is what "did that help?" is measured against: mark it, change one thing, look again.
    private void MarkBaseline_Click(object sender, RoutedEventArgs e)
    {
        if (SystemStats.ReadMemoryDetails() is not { } now) return;
        _baseline = (DateTime.Now, now);
        Log(Loc.Instance.Format("Msg_BaselineSet", HealthVerdict.Gb(now.AvailableBytes), HealthVerdict.Gb(now.CommitBytes)));
        UpdateOverview(force: true);
    }

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        UpdateOverview(force: true);
        var report = SystemReport.Build(new SystemReport.Input(
            Now: DateTime.Now,
            AppVersion: AppVersion,
            OsVersion: Environment.OSVersion.VersionString,
            ProcessorCount: Environment.ProcessorCount,
            Uptime: Uptime,
            Memory: _lastMemory,
            Baseline: _baseline,
            Status: CurrentAutoStatus(),
            Verdict: _verdict,
            Families: _families,
            Crashes: _crashes,
            Spikes: _spikes.Items));
        try
        {
            System.Windows.Clipboard.SetText(report);
            Log(Loc.Instance["Msg_ReportCopied"]);
        }
        catch (Exception ex)
        {
            // Another program can hold the clipboard open for a moment; the user can simply click again.
            Log(new ActionResult(false, "Msg_ReportCopyFailed", ex.Message));
        }
    }
}
