using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using BgOptimizer.Localization;
using BgOptimizer.Services;
using Brush = System.Windows.Media.Brush;
using ProgressBar = System.Windows.Controls.ProgressBar;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace BgOptimizer;

// Settings tab: view-only mode and the System load panel (live CPU / memory / disk / GPU bars, a limit slider
// and an optional alert). Everything here only reads the system; view-only mode is what stops the app changing it.
public partial class MainWindow
{
    private readonly LoadSampler _loadSampler = new();
    private readonly LoadWatch _loadWatch = new();
    private readonly LoadPressure _loadPressure = new();
    private SystemStatsSnapshot _latestStats;
    private ExtraLoad _extraLoad;
    private readonly List<LoadMeter> _meters = new();

    // Processes already reported as "would be acted on" in this episode of memory pressure, so the log
    // gets one line per process instead of one per tick. Negative ids are the would-freeze list.
    private readonly HashSet<int> _wouldAct = new();

    /// <summary>One bar of the System load panel: label, bar with the limit marker, and the value text.</summary>
    private sealed class LoadMeter
    {
        public LoadMeter(string id, Func<string> label) { Id = id; LabelText = label; }

        public string Id { get; }
        public Func<string> LabelText { get; }
        public TextBlock Label { get; } = new() { VerticalAlignment = VerticalAlignment.Center };
        public TextBlock Value { get; } = new() { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
        public ProgressBar Bar { get; set; } = null!;
        public ColumnDefinition BeforeLimit { get; } = new();
        public ColumnDefinition AfterLimit { get; } = new();
    }

    private void InitSettingsTab()
    {
        _meters.Add(NewMeter("cpu", () => Loc.Instance["Lbl_Cpu"].TrimEnd(':', ' ')));
        _meters.Add(NewMeter("mem", () => Loc.Instance["Lbl_Memory"].TrimEnd(':', ' ')));
        _meters.Add(NewMeter("disk", () => Loc.Instance["Set_LoadDisk"]));
        _meters.Add(NewMeter("gpu", () => Loc.Instance["Set_LoadGpu"]));
        foreach (var meter in _meters) LoadMeterPanel.Children.Add(BuildMeterRow(meter));

        LoadLimitSlider.ValueChanged += (_, _) => { ApplyLimitChange(); };
        ViewOnlyCheck.Checked += (_, _) => { if (!_revertingViewOnly) ApplyViewOnlyState(true, announce: true); };
        ViewOnlyCheck.Unchecked += ViewOnlyCheck_Unchecked;
        CodeSetButton.Click += CodeSet_Click;
        CodeRemoveButton.Click += CodeRemove_Click;
        LoadAlertCheck.Checked += (_, _) => _loadWatch.Reset();
        AutoOptimizeOnLoadCheck.Checked += (_, _) => _loadPressure.Reset();
        Loc.Instance.PropertyChanged += (_, _) => { RefreshMeterText(); UpdateLoadLimitText(); UpdateCodeUi(); };

        // View-only mode means nothing here can be acted on, so rows can't be picked in the lists whose buttons
        // act on the selection. (The Checks lists stay selectable: "Open location" only reads.)
        foreach (var grid in new[] { ProcessGrid, StartupGrid, ServiceGrid })
            grid.SelectionChanged += (_, _) => ClearSelectionInViewOnly(grid);

        ApplyLimitChange();
        RefreshMeterText();
        UpdateCodeUi();
        if (_legacyCodeIgnored) Log(Loc.Instance["Msg_ViewOnlyCodeLegacy"]);
    }

    private void ClearSelectionInViewOnly(System.Windows.Controls.DataGrid grid)
    {
        if (!ViewOnlyMode.Enabled || grid.SelectedItems.Count == 0) return;
        // Not inside the SelectionChanged call itself: the grid is still updating its selection there.
        Dispatcher.BeginInvoke(new Action(() => { if (ViewOnlyMode.Enabled) grid.UnselectAll(); }));
    }

    private LoadMeter NewMeter(string id, Func<string> label) => new(id, label);

    private FrameworkElement BuildMeterRow(LoadMeter m)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });

        Grid.SetColumn(m.Label, 0);

        m.Bar = new ProgressBar { Style = (Style)FindResource("LoadBar"), VerticalAlignment = VerticalAlignment.Center };
        // The limit marker: a 2 px white line placed by splitting the bar's width into "below the limit" and "above it".
        var marker = new Grid { IsHitTestVisible = false, Margin = new Thickness(1, 0, 1, 0), VerticalAlignment = VerticalAlignment.Center };
        marker.ColumnDefinitions.Add(m.BeforeLimit);
        marker.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2) });
        marker.ColumnDefinitions.Add(m.AfterLimit);
        var line = new Rectangle { Width = 2, Height = 22, Fill = (Brush)FindResource("TextBrush"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(line, 1);
        marker.Children.Add(line);

        var barHost = new Grid { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        barHost.Children.Add(m.Bar);
        barHost.Children.Add(marker);
        Grid.SetColumn(barHost, 1);

        Grid.SetColumn(m.Value, 2);
        row.Children.Add(m.Label);
        row.Children.Add(barHost);
        row.Children.Add(m.Value);
        return row;
    }

    private void RefreshMeterText()
    {
        foreach (var m in _meters)
        {
            m.Label.Text = m.LabelText();
            System.Windows.Automation.AutomationProperties.SetName(m.Bar, m.LabelText());
        }
        UpdateLoadPanel();
    }

    private int LoadLimit => (int)Math.Round(LoadLimitSlider.Value);

    private void ApplyLimitChange()
    {
        UpdateLoadLimitText();
        foreach (var m in _meters)
        {
            m.BeforeLimit.Width = new GridLength(LoadLimit, GridUnitType.Star);
            m.AfterLimit.Width = new GridLength(Math.Max(100 - LoadLimit, 0.0001), GridUnitType.Star);
        }
        _loadWatch.Reset(); // a new limit starts a new count
        _loadPressure.Reset();
        UpdateLoadPanel();
    }

    private void UpdateLoadLimitText() => LoadLimitValueText.Text = Loc.Instance.Format("Set_LoadLimitValue", LoadLimit);

    /// <summary>Paints the four bars from the latest samples and, if the alert is on, announces sustained overload.</summary>
    private void UpdateLoadPanel()
    {
        if (_meters.Count == 0) return;
        var loads = CurrentLoads();

        // Nothing is painted for a window nobody can see; it is painted when the window comes back.
        if (OnScreen) PaintLoadPanel(loads);

        if (LoadAlertCheck.IsChecked != true) return;
        // A game or a film at full screen is supposed to load the machine; a tray balloon in the middle of it only gets in
        // the way. The samples still count, so a load that outlasts the game is reported once it is over.
        if (_gameName is not null || _fullScreen) return;
        foreach (var id in _loadWatch.Evaluate(DateTime.UtcNow, loads, LoadLimit))
            AnnounceHighLoad(id, loads[id]!.Value);
    }

    /// <summary>Only paints. Kept apart from <see cref="UpdateLoadPanel"/> because that also counts a sample towards the alert.</summary>
    private void PaintLoadPanel(Dictionary<string, double?>? loads = null)
    {
        if (_meters.Count == 0) return;
        loads ??= CurrentLoads();
        foreach (var m in _meters) PaintMeter(m, loads[m.Id]);
    }

    private Dictionary<string, double?> CurrentLoads()
    {
        var stats = _latestStats;
        var memoryPercent = stats.TotalMemoryBytes > 0 ? stats.UsedMemoryBytes * 100.0 / stats.TotalMemoryBytes : 0;
        return new Dictionary<string, double?>
        {
            ["cpu"] = stats.CpuPercent,
            ["mem"] = memoryPercent,
            ["disk"] = _extraLoad.DiskPercent,
            ["gpu"] = _extraLoad.GpuPercent,
        };
    }

    /// <summary>One sample per refresh for "Optimize automatically when load stays above the limit" (see <see cref="LoadPressure"/>).</summary>
    private void UpdateLoadPressure()
    {
        if (AutoOptimizeOnLoadCheck.IsChecked != true) { _loadPressure.Reset(); return; }
        // The graphics load still raises the alert, but it never makes the app act: slowing background programs takes
        // nothing off the GPU, and a busy GPU almost always means a game or a video the user is watching, whose
        // launcher, overlay and driver software must not be slowed (that is what happened on 2026-12-14).
        var loads = CurrentLoads().Where(kv => kv.Key != "gpu").ToDictionary(kv => kv.Key, kv => kv.Value);
        _loadPressure.Update(loads, LoadLimit);
    }

    private void PaintMeter(LoadMeter m, double? value)
    {
        if (value is not { } v)
        {
            m.Bar.Value = 0;
            m.Value.Text = Loc.Instance["Set_LoadUnavailable"];
            m.Value.Foreground = (Brush)FindResource("TextFaintBrush");
            return;
        }

        var above = v > LoadLimit;
        m.Bar.Value = v;
        // Colour is never the only signal: the text also says "above limit".
        m.Bar.Foreground = (Brush)FindResource(above ? "DangerBrush" : "AccentBrush");
        m.Value.Foreground = (Brush)FindResource(above ? "DangerTextBrush" : "TextBrush");
        m.Value.Text = Loc.Instance.Format("Set_LoadLimitValue", Math.Round(v)) + (above ? "  ▲ " + Loc.Instance["Set_LoadAbove"] : "");
    }

    private void AnnounceHighLoad(string id, double value)
    {
        var meter = _meters.First(m => m.Id == id);
        var name = meter.LabelText();
        var busiest = BusiestPrograms(id);
        var message = busiest.Length > 0
            ? Loc.Instance.Format("Msg_LoadHigh", name, Math.Round(value), LoadLimit, busiest)
            : Loc.Instance.Format("Msg_LoadHighPlain", name, Math.Round(value), LoadLimit);

        Log(message);
        // The log is enough while the window is open; a hidden app has no other way to speak up.
        if (!OnScreen)
            _trayIcon?.ShowBalloonTip(5000, Loc.Instance["AppTitle"], message, System.Windows.Forms.ToolTipIcon.Warning);
    }

    // Per name (a browser is dozens of processes) and only for the two loads that have a per-process figure.
    private string BusiestPrograms(string id)
    {
        var top = id switch
        {
            "cpu" => _processes.Where(p => p.CpuKnown && p.CpuPercent >= 1)
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: Labelled(g.Key, g.Count()), Rank: g.Sum(p => p.CpuPercent), Text: $"{g.Sum(p => p.CpuPercent):0}%")),
            "mem" => _processes.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: Labelled(g.Key, g.Count()), Rank: (double)g.Sum(p => p.MemoryBytes), Text: CleanupService.FormatBytes(g.Sum(p => p.MemoryBytes)))),
            _ => Enumerable.Empty<(string Name, double Rank, string Text)>(),
        };
        return string.Join(", ", top.OrderByDescending(t => t.Rank).Take(3).Select(t => $"{t.Name} {t.Text}"));
    }

    /// <summary>"svchost" alone reads as one hog; Windows runs dozens of them, so a group of several says how many ("svchost ×84").</summary>
    internal static string Labelled(string name, int instances) => instances > 1 ? $"{name} ×{instances}" : name;

    // ---------- View-only mode ----------

    /// <summary>Puts the app in or out of view-only mode. Turning it on first releases anything the app had slowed or frozen.</summary>
    private void ApplyViewOnlyState(bool on, bool announce = false)
    {
        ViewOnlyMode.Enabled = on;
        ViewOnlyBanner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            ProcessGrid.UnselectAll();
            StartupGrid.UnselectAll();
            ServiceGrid.UnselectAll();
        }
        if (!announce) return;

        if (on)
        {
            // Release is an undo, which view-only mode never blocks.
            RestoreAutoThrottled();
            _wouldAct.Clear();
        }
        Log(Loc.Instance[on ? "Msg_ViewOnlyOn" : "Msg_ViewOnlyOff"]);
        if (!_lockStore.SetViewOnly(on)) Log(Loc.Instance["Msg_ViewOnlyNotSaved"]);
        SaveSettings();
    }

    // ---------- Code lock ----------

    // The mode, the code hash and the wrong-try count live in the administrator-only LockStore (see there).
    private readonly LockStore _lockStore = new();
    private string? _codeHash;          // null: no code is set
    private int _codeFailures;
    private DateTime _codeLockedUntil;  // after repeated wrong codes: no checking until then
    private bool _revertingViewOnly;    // true while the switch is put back after a refused unlock
    private bool _legacyCodeIgnored;    // a 1.2.0 code was found in settings.json and not trusted

    /// <summary>The switch was turned off: with a code set, the mode only follows once the code has been entered.</summary>
    private void ViewOnlyCheck_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_revertingViewOnly) return;
        if (_codeHash is not null && !AskForCurrentCode("Set_CodeEnterTitle", "Set_CodeEnterMsg"))
        {
            // The mode never actually turned off (that only happens in ApplyViewOnlyState), so just put the switch back.
            _revertingViewOnly = true;
            try { ViewOnlyCheck.IsChecked = true; }
            finally { _revertingViewOnly = false; }
            Log(Loc.Instance["Msg_ViewOnlyStays"]);
            return;
        }
        ApplyViewOnlyState(false, announce: true);
    }

    /// <summary>Prompts until the right code is typed (true) or the user gives up (false). Wrong tries slow down after the second.</summary>
    private bool AskForCurrentCode(string titleKey, string messageKey)
    {
        var hash = _codeHash;
        var accepted = CodeDialog.Ask(this, Loc.Instance[titleKey], Loc.Instance[messageKey],
            Loc.Instance["Set_CodeOk"], Loc.Instance["Set_CodeCancel"], typed =>
            {
                // Capped, so a damaged stored time can never lock the switch for longer than the longest normal wait.
                var wait = (int)Math.Ceiling(Math.Min(60.0, (_codeLockedUntil - DateTime.UtcNow).TotalSeconds));
                if (wait > 0) return Loc.Instance.Format("Set_CodeWait", wait);
                if (ViewOnlyLock.Verify(typed, hash))
                {
                    _codeFailures = 0;
                    _codeLockedUntil = DateTime.MinValue;
                    _lockStore.SetFailures(0, DateTime.MinValue);
                    return null;
                }

                _codeFailures++;
                Log(Loc.Instance["Msg_ViewOnlyCodeWrong"]);
                var next = ViewOnlyLock.WaitSeconds(_codeFailures);
                if (next > 0) _codeLockedUntil = DateTime.UtcNow.AddSeconds(next);
                // Kept across restarts: quitting and relaunching must not reset the slow-down.
                _lockStore.SetFailures(_codeFailures, _codeLockedUntil);
                return next <= 0 ? Loc.Instance["Set_CodeWrong"] : Loc.Instance.Format("Set_CodeWait", next);
            });
        return accepted is not null;
    }

    private void CodeSet_Click(object sender, RoutedEventArgs e)
    {
        var changing = _codeHash is not null;
        if (changing && !AskForCurrentCode("Set_CodeEnterTitle", "Set_CodeCurrentMsg")) return;

        var code = CodeDialog.Ask(this, Loc.Instance["Set_CodeNewTitle"], Loc.Instance["Set_CodeNewMsg"],
            Loc.Instance["Set_CodeOk"], Loc.Instance["Set_CodeCancel"],
            typed => typed.Length < ViewOnlyLock.MinLength ? Loc.Instance.Format("Set_CodeTooShort", ViewOnlyLock.MinLength) : null,
            repeatLabel: Loc.Instance["Set_CodeRepeat"], mismatchText: () => Loc.Instance["Set_CodeMismatch"]);
        if (code is null) return;

        var hash = ViewOnlyLock.Create(code);
        // Not in memory only: a lock that would vanish on restart must not look like it is on.
        if (!_lockStore.SetCodeHash(hash)) { Log(Loc.Instance["Msg_ViewOnlyNotSaved"]); return; }
        _codeHash = hash;
        _codeFailures = 0;
        _codeLockedUntil = DateTime.MinValue;
        UpdateCodeUi();
        Log(Loc.Instance[changing ? "Msg_ViewOnlyCodeChanged" : "Msg_ViewOnlyCodeSet"]);
    }

    private void CodeRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_codeHash is null || !AskForCurrentCode("Set_CodeEnterTitle", "Set_CodeCurrentMsg")) return;
        if (!_lockStore.SetCodeHash(null)) { Log(Loc.Instance["Msg_ViewOnlyNotSaved"]); return; }
        _codeHash = null;
        _codeFailures = 0;
        _codeLockedUntil = DateTime.MinValue;
        UpdateCodeUi();
        Log(Loc.Instance["Msg_ViewOnlyCodeRemoved"]);
    }

    private void UpdateCodeUi()
    {
        var locked = _codeHash is not null;
        CodeStatusText.Text = Loc.Instance[locked ? "Set_CodeOn" : "Set_CodeOff"];
        CodeSetButton.Content = Loc.Instance[locked ? "Set_CodeChange" : "Set_CodeSet"];
        CodeRemoveButton.Content = Loc.Instance["Set_CodeRemove"];
        CodeRemoveButton.IsEnabled = locked;
    }

    /// <summary>For handlers that would open a confirmation dialog or start work: say so up front instead of asking and then refusing.</summary>
    private bool ViewOnlyBlocks()
    {
        if (!ViewOnlyMode.Enabled) return false;
        Log(Loc.Instance["Msg_ViewOnlyNothingChanged"]);
        return true;
    }

    /// <summary>What Auto-Optimize would have done under the current memory pressure, one log line per process and episode.</summary>
    private void ReportWhatWouldHappen(HashSet<int> foreground)
    {
        foreach (var entry in _workloadOptimizer.GetIdleCandidates(_processes, foreground))
            if (_wouldAct.Add(entry.Pid))
                Log(Loc.Instance.Format("Msg_ViewOnlyWouldThrottle", entry.Name, entry.Pid));

        if (AllowSuspendCheck.IsChecked != true) return;
        foreach (var entry in _workloadOptimizer.GetLongIdleCandidates(_processes, foreground))
            if (_wouldAct.Add(-entry.Pid))
                Log(Loc.Instance.Format("Msg_ViewOnlyWouldSuspend", entry.Name, entry.Pid));
    }

    // The tab's SelectionChanged also bubbles up from combo boxes and grids inside the tabs.
    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabs)) return;
        ProcessControls.Visibility = ProcessesTab.IsSelected ? Visibility.Visible : Visibility.Collapsed;
        // Fresh numbers as soon as the tab opens, rather than after the next 5 s tick: disk/GPU load (Settings), the
        // battery line and the thermal readout (Power & Cooling). Those are only read while their tab is showing.
        if ((SettingsTab.IsSelected || SecurityTab.IsSelected || PowerTab.IsSelected) && _refreshTimer.IsEnabled) _ = TickAsync();
        // The power plan can be changed elsewhere (Windows settings, MyASUS), so what is shown is read again whenever the tab opens.
        if (PowerTab.IsSelected) { _ = RefreshCpuLimitAsync(); _ = RefreshPowerAsync(); }
        if (OverviewTab.IsSelected) UpdateOverview(force: true);
    }
}
