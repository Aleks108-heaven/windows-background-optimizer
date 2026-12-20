using System.Diagnostics;
using System.Windows;
using BgOptimizer.Localization;
using BgOptimizer.Models;
using BgOptimizer.Services;

namespace BgOptimizer;

// Auto-Optimize: the automatic part of the app (free-RAM and load triggers, game mode, release). Kept out of
// MainWindow.xaml.cs so the rules that act without a click can be read in one place.
public partial class MainWindow
{
    // ---------- Auto-Optimize ----------

    // Game mode: the biggest running game (null when none) and whether the foreground app is full screen.
    private string? _gameName;
    private bool _fullScreen;
    // What the status line says about the triggers, kept from the last tick.
    private double _lastFreeGb, _lastThresholdGb = 2;
    // Which trigger started the current episode, so the log names the right one when it ends.
    private bool _episodeByRam;

    // Runs on every refresh. Then the status line and the tray tooltip say what happened, so it is always visible
    // whether Auto-Optimize is watching, acting, paused for a game, or off.
    private void AutoOptimizeTick()
    {
        AutoOptimizeCore();
        UpdateAutoStatus();
    }

    // Only acts when a switch is on; entirely idle-CPU driven (see WorkloadOptimizer), never touches the browser,
    // whatever window is focused, a game or what a game needs, and only ever uses BelowNormal, never Idle.
    private void AutoOptimizeCore()
    {
        var foregroundOwners = ForegroundWindow.GetForegroundPids();
        // Everything that belongs to the app being used (helpers, Store-app process) is exempt.
        var foreground = WorkloadOptimizer.ExpandForeground(_processes, foregroundOwners);
        foreach (var p in _processes)
        {
            p.IsForeground = foregroundOwners.Contains(p.Pid);
            p.IsSuspended = _autoSuspended.ContainsKey(p.Pid);
        }

        // Game mode is worked out first and on every tick, even with Auto-Optimize off: the running games also guard
        // the manual buttons ("Free RAM (all)" is clicked with this window in front, so the game is in the background).
        var games = GameDetector.MarkGames(_processes);
        ProtectedItems.SetRunningGames(games.Select(g => g.Name));
        UpdateGameMode(games.MaxBy(g => g.MemoryBytes)?.Name, GameDetector.IsForegroundFullScreen());

        _workloadOptimizer.UpdateStreaks(_processes, foreground);
        ReleaseForeground(foreground);

        // Two independent triggers: free RAM under the threshold (the Auto-Optimize switch) and a load held above
        // the limit (the Settings switch). Either one starts the same gentle action; both must be over to release.
        var byRam = AutoOptimizeCheck.IsChecked == true;
        var byLoad = AutoOptimizeOnLoadCheck.IsChecked == true;
        if (!byRam && !byLoad)
        {
            _belowThreshold = false;
            if (_autoThrottled.Count > 0 || _autoSuspended.Count > 0) RestoreAutoThrottled();
            return;
        }

        // While a game runs or anything is full screen nothing is changed automatically, and what was changed before
        // is given back now: a game needs its launcher, overlay and graphics software at full speed, and its own load
        // (GPU at 99% is normal in a game) is not a problem for the app to solve.
        if (_gameName is not null || _fullScreen)
        {
            if (_autoThrottled.Count > 0 || _autoSuspended.Count > 0) RestoreAutoThrottled();
            _belowThreshold = false;
            _loadPressure.Reset(); // so the game's own load cannot start an episode the moment it closes
            _wouldAct.Clear();
            return;
        }

        var ramPressure = false;
        var ramRecovered = true;
        var thresholdGb = 2.0;
        long freeBytes = 0;
        if (byRam)
        {
            // Invariant parsing (accepting a comma too): with the current culture "2.5" reads as 25 in
            // locales where "." is the thousands separator, which would keep throttling permanently on.
            if (!double.TryParse(AutoOptimizeThresholdBox.Text.Trim().Replace(',', '.'),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture,
                    out thresholdGb) || thresholdGb <= 0) thresholdGb = 2;
            var stats = _systemStats.Sample();
            // Never more than a third of the installed RAM: a fixed "2 GB" is half of a 4 GB laptop, where free memory
            // would always be "below the threshold" and Auto-Optimize could never stand down (see RamPolicy).
            var thresholdBytes = RamPolicy.EffectiveThresholdBytes((long)(thresholdGb * BytesPerGb), stats.TotalMemoryBytes);
            if (thresholdBytes < (long)(thresholdGb * BytesPerGb) && _cappedThresholdLogged != thresholdGb)
            {
                _cappedThresholdLogged = thresholdGb;
                Log(Loc.Instance.Format("Msg_ThresholdCapped", thresholdGb.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture),
                    FormatGb(thresholdBytes), FormatGb(stats.TotalMemoryBytes)));
            }
            thresholdGb = (double)thresholdBytes / BytesPerGb;
            freeBytes = stats.TotalMemoryBytes - stats.UsedMemoryBytes;
            ramPressure = freeBytes < thresholdBytes;
            ramRecovered = freeBytes > thresholdBytes + HysteresisBytes;
            _lastFreeGb = (double)freeBytes / BytesPerGb;
            _lastThresholdGb = thresholdGb;
        }
        var loadPressure = byLoad && _loadPressure.Active;
        var loadRecovered = !loadPressure;

        if (ramPressure || loadPressure)
        {
            if (!_belowThreshold)
            {
                _belowThreshold = true;
                _episodeByRam = ramPressure;
                var why = ramPressure
                    ? $"Memory pressure: {FormatGb(freeBytes)} GB free is below the {thresholdGb:0.##} GB threshold"
                    : $"Load pressure: {string.Join(", ", _loadPressure.Causes)} stayed above the {LoadLimit} % limit";
                ActionLog.Write($"{why}; Auto-Optimize is {(ViewOnlyMode.Enabled ? "only observing (view-only mode)" : "acting")}.");
            }
            if (ViewOnlyMode.Enabled)
            {
                ReportWhatWouldHappen(foreground); // same candidates, nothing touched
                return;
            }
            foreach (var entry in _workloadOptimizer.GetIdleCandidates(_processes, foreground))
            {
                if (_autoThrottled.ContainsKey(entry.Pid)) continue;
                if (!Enum.TryParse<ProcessPriorityClass>(entry.Priority, out var original)) continue;

                // At most one trim per program per 10 minutes, so a trim that makes RAM look recovered cannot start a loop.
                if (_workloadOptimizer.ClaimTrim(entry.Pid, DateTime.UtcNow))
                    ProcessMonitor.TrimMemory(entry.Pid, entry.Name);
                var result = ProcessMonitor.SetPriority(entry.Pid, entry.Name, ProcessPriorityClass.BelowNormal);
                if (result.Ok)
                {
                    _autoThrottled[entry.Pid] = (entry.Name, original);
                    Log(Loc.Instance.Format("Msg_AutoThrottled", entry.Name, entry.Pid));
                }
            }

            // Freezing is the stronger step the user agreed to for low free RAM; a high load alone never triggers it.
            if (ramPressure && AllowSuspendCheck.IsChecked == true)
            {
                // Never a program with a window on screen: a frozen window turns "Not responding", Windows offers to close
                // it, and closing it loses its work. Freezing is for background helpers only.
                var withWindows = ForegroundWindow.GetPidsWithVisibleWindows();
                var longIdle = _workloadOptimizer.GetLongIdleCandidates(_processes, foreground)
                    .Where(p => !withWindows.Contains(p.Pid)).ToList();
                if (longIdle.Count > 0 && !_autoSuspendConsentGiven)
                {
                    if (!ConfirmDialog.Show(this, Loc.Instance["Dlg_AutoSuspendTitle"], Loc.Instance["Dlg_AutoSuspendMessage"],
                            null, danger: true, Loc.Instance["Dlg_Confirm"], Loc.Instance["Dlg_Cancel"]))
                    {
                        AllowSuspendCheck.IsChecked = false;
                        longIdle = new List<ProcessEntry>();
                    }
                    else
                    {
                        _autoSuspendConsentGiven = true;
                    }
                }

                foreach (var entry in longIdle)
                {
                    if (_autoSuspended.ContainsKey(entry.Pid)) continue;
                    var result = ProcessMonitor.SuspendProcess(entry.Pid, entry.Name);
                    if (result.Ok)
                    {
                        _autoSuspended[entry.Pid] = entry.Name;
                        entry.IsSuspended = true;
                        PersistSuspended(); // written right after each freeze, so a crash can't strand it
                        Log(result);
                    }
                }
            }

            SuspendedCountText.Text = _autoSuspended.Count > 0
                ? Loc.Instance.Format("Lbl_SuspendedCount", _autoSuspended.Count)
                : "";
        }
        else if (ramRecovered && loadRecovered)
        {
            if (_belowThreshold)
            {
                _belowThreshold = false;
                // Named after the trigger that started the episode: a load episode used to be logged as "memory pressure
                // over" whenever the RAM switch was also on, which hid what had really happened.
                ActionLog.Write(_episodeByRam
                    ? $"Memory pressure over: {FormatGb(freeBytes)} GB free; releasing anything Auto-Optimize changed."
                    : "Load pressure over: every load is back under the limit; releasing anything Auto-Optimize changed.");
            }
            _wouldAct.Clear(); // a later episode may name the same processes again
            RestoreAutoThrottled();
        }
    }

    // Edge-detects the free-RAM threshold so the action log records when pressure began and ended
    // without one line per tick.
    private bool _belowThreshold;

    // The threshold value for which the "lowered for this PC's RAM" line was last written, so it appears once, not per tick.
    private double _cappedThresholdLogged;

    private void RestoreAutoThrottled()
    {
        foreach (var (pid, (name, priority)) in _autoThrottled)
            ProcessMonitor.SetPriority(pid, name, priority, undo: true);
        if (_autoThrottled.Count > 0) Log(Loc.Instance.Format("Msg_AutoRestored", _autoThrottled.Count));
        _autoThrottled.Clear();

        ResumeAutoSuspended();
    }

    private void ResumeAutoSuspended()
    {
        foreach (var (pid, name) in _autoSuspended.ToList())
            ResumeOne(pid, name);
        _autoSuspended.Clear();
        PersistSuspended();
        SuspendedCountText.Text = "";
    }

    private void PersistSuspended() =>
        SuspendedStore.Save(_autoSuspended.Select(kv => (kv.Key, kv.Value)));

    private void ResumeOne(int pid, string name)
    {
        var result = ProcessMonitor.ResumeProcess(pid, name);
        if (result.Ok) Log(result);
        var entry = _processes.FirstOrDefault(p => p.Pid == pid);
        if (entry != null) entry.IsSuspended = false;
    }

    // Auto-Optimize must never keep holding the app the user just switched to: anything it froze
    // or slowed that now belongs to the foreground is released immediately, not when RAM recovers.
    private void ReleaseForeground(HashSet<int> foreground)
    {
        var resumed = _autoSuspended.Keys.Where(foreground.Contains).ToList();
        foreach (var pid in resumed)
        {
            ResumeOne(pid, _autoSuspended[pid]);
            _autoSuspended.Remove(pid);
        }
        if (resumed.Count > 0) PersistSuspended();
        if (resumed.Count > 0)
            SuspendedCountText.Text = _autoSuspended.Count > 0
                ? Loc.Instance.Format("Lbl_SuspendedCount", _autoSuspended.Count)
                : "";

        foreach (var pid in _autoThrottled.Keys.Where(foreground.Contains).ToList())
        {
            var (name, priority) = _autoThrottled[pid];
            ProcessMonitor.SetPriority(pid, name, priority, undo: true);
            _autoThrottled.Remove(pid);
        }
    }

    private void ResumeAllSuspended_Click(object sender, RoutedEventArgs e) => ResumeAutoSuspended();

    // Kills a single memory-hog PID rather than the whole app: safe for browser helper
    // processes (the browser respawns a fresh one), and blocked outright for anything
    // protected or interactive by the same rule every other destructive action follows.
    private void RestartHog_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ProcessEntry entry) return;
        if (ViewOnlyBlocks()) return;
        if (entry.IsProtected) { LogBlocked(entry); return; }
        // A game is big by nature; "Restart" on it would end the game, and on its launcher or graphics software it would
        // break the running game. Ending one on purpose is still possible with "Kill Selected", which names it first.
        if (entry.IsGame || ProtectedItems.IsGameSupport(entry.Name))
        {
            Log(new ActionResult(false, entry.IsGame ? "Msg_ProcessGame" : "Msg_ProcessGameSupport", entry.Name));
            return;
        }

        var items = new List<string> { $"{entry.Name}  —  PID {entry.Pid}, {entry.MemoryDisplay}" };
        if (!ConfirmDialog.Show(this, Loc.Instance["Dlg_KillTitle"], Loc.Instance["Dlg_KillMessage"], items,
                danger: true, Loc.Instance["Btn_KillConfirm"], Loc.Instance["Dlg_Cancel"]))
            return;

        Log(ProcessMonitor.Kill(entry.Pid, entry.Name));
        RefreshProcesses();
    }

    // ---------- Game mode and status ----------

    /// <summary>Remembers the game state and writes one log line when it starts or ends, never one per tick.</summary>
    private void UpdateGameMode(string? gameName, bool fullScreen)
    {
        var wasOn = _gameName is not null || _fullScreen;
        var isOn = gameName is not null || fullScreen;
        if (isOn && (!wasOn || !string.Equals(gameName, _gameName, StringComparison.OrdinalIgnoreCase)))
            Log(gameName is not null
                ? Loc.Instance.Format("Msg_GameModeOn", gameName)
                : Loc.Instance["Msg_FullScreenOn"]);
        else if (!isOn && wasOn)
            Log(Loc.Instance["Msg_GameModeOff"]);
        _gameName = gameName;
        _fullScreen = fullScreen;
    }

    private VerdictLine CurrentAutoStatus() => AutoStatus.Describe(new AutoStatus.State(
        ViewOnly: ViewOnlyMode.Enabled,
        ByRam: AutoOptimizeCheck.IsChecked == true,
        ByLoad: AutoOptimizeOnLoadCheck.IsChecked == true,
        GameName: _gameName,
        FullScreen: _fullScreen,
        Throttled: _autoThrottled.Count,
        Suspended: _autoSuspended.Count,
        Acting: _belowThreshold,
        LoadCoolingDown: _loadPressure.CoolingDown,
        FreeGb: _lastFreeGb,
        ThresholdGb: _lastThresholdGb));

    /// <summary>The one-line status at the top of the window and in the tray icon's tooltip.</summary>
    private void UpdateAutoStatus()
    {
        var status = CurrentAutoStatus();
        StatusText.Text = status.Text;
        StatusDot.Fill = (System.Windows.Media.Brush)FindResource(status.Level switch
        {
            HealthLevel.Warn => "WarnBrush",
            HealthLevel.Bad => "DangerBrush",
            HealthLevel.Info => "TextFaintBrush",
            _ => "GoodBrush",
        });
        if (_trayIcon is not null)
        {
            // A tray tooltip holds at most 127 characters.
            var tip = $"{Loc.Instance["AppTitle"]}: {status.Text}";
            _trayIcon.Text = tip.Length > 127 ? tip[..126] + "…" : tip;
        }
    }
}
