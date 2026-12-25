using System.Diagnostics;
using System.Windows;
using BgOptimizer.Localization;
using BgOptimizer.Models;
using BgOptimizer.Services;

namespace BgOptimizer;

// "I end it and it comes back": who starts a program, what to do about it, and noticing when it returned.
public partial class MainWindow
{
    private List<NetConnection> _network = new();

    // A JSON file with everything the app knows, in its own folder, plus the week in one log line.
    private async void SaveAnalysis_Click(object sender, RoutedEventArgs e)
    {
        if (!BeginBusy()) return;
        try
        {
            var returns = (_returnHistory ??= new ReturnHistory()).Recent(DateTime.UtcNow);
            var week = AnalysisReport.Summarize(returns, _crashes, _spikes.Items, DateTime.Now);
            var (memory, families, crashes, spikes) = (_lastMemory, _families.ToList(), _crashes.ToList(), _spikes.Items.ToList());
            var lookAlikes = _processes.Where(p => p.LookAlike is not null).ToList();
            var json = await Task.Run(() => AnalysisReport.Build(week, memory, families, crashes, spikes, returns,
                _startupManager.GetAll(), AgentManager.ReadServices(), NetworkConnections.Read(), ProtectionReader.Read(), lookAlikes));
            var path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BgOptimizer",
                $"report-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            if (!SafeAppData.WriteAllText(path, json)) { Log(new ActionResult(false, "Msg_AnalysisNotSaved", path)); return; }
            Log(Loc.Instance.Format("Msg_Week", week.Returns, week.ReturnedMost.Count == 0 ? "—" : string.Join(", ", week.ReturnedMost),
                week.Crashes, week.Hangs, week.BusyMoments));
            Log(Loc.Instance.Format("Msg_AnalysisSaved", path));
            ExplorerLauncher.Open(path, select: true);
        }
        catch (Exception ex) { Log(ex.Message); }
        finally { EndBusy(); }
    }

    private async void NetworkScan_Click(object sender, RoutedEventArgs e)
    {
        NetworkStatusText.Text = Loc.Instance["Ck_Scanning"];
        try { _network = await Task.Run(NetworkConnections.Read); }
        catch (Exception ex) { NetworkStatusText.Text = Loc.Instance.Format("Ck_Failed", ex.Message); return; }
        ShowNetwork();
    }

    private void NetworkFilter_Click(object sender, RoutedEventArgs e) => ShowNetwork();

    private void ShowNetwork()
    {
        var rows = NetworkHideLocalCheck.IsChecked == true ? _network.Where(c => c.NoteKey != "Net_Note_Local").ToList() : _network;
        NetworkGrid.ItemsSource = rows;
        NetworkStatusText.Text = Loc.Instance.Format("Net_Summary", _network.Count(c => c.NoteKey == "Net_Note_Remote"),
            _network.Count(c => c.NoteKey == "Net_Note_AllNetworks"), _network.Select(c => c.Pid).Distinct().Count());
    }

    private readonly ReturnWatch _returnWatch = new();
    private ReturnHistory? _returnHistory;
    private bool _agentCheckRunning;

    /// <summary>Reports startup entries, tasks and services added since the last check, once each, with their signature.</summary>
    private async Task CheckNewAgentsAsync(IReadOnlyList<StartupEntry> startup)
    {
        if (_agentCheckRunning || ViewOnlyMode.Enabled) return; // view-only: the remembered list is not rewritten either
        _agentCheckRunning = true;
        try
        {
            var (fresh, now, first) = await Task.Run(() =>
            {
                var current = AgentWatch.Items(startup, AgentManager.ReadServices()).ToList();
                var known = _lockStore.LoadAgentBaseline();
                var added = AgentWatch.NewSince(known, current)
                    .Select(i => (Item: i, Sig: SignatureCheck.Verify(i.Path))).ToList();
                return (added, current, !AgentWatch.IsCurrent(known));
            });
            if (_closed) return;
            foreach (var (item, sig) in fresh)
                Log(new ActionResult(!sig.IsBad && item.Path is not null, "Msg_NewAgent", item.Kind, item.Name, item.Command,
                    item.Path is null ? "▲ " + Loc.Instance["Sig_Host"] : (sig.Status switch { SignatureStatus.Signed => "✔ " + sig.Signer, SignatureStatus.Catalog => "✔ ", SignatureStatus.Unknown => "? ", SignatureStatus.NotSigned => "▲ ", _ => "◆ " })
                    + (sig.Status == SignatureStatus.Signed ? "" : Loc.Instance[$"Sig_{sig.Status}"])));
            if (!_lockStore.SetAgentBaseline(now.Select(i => i.Key))) return;
            if (first) Log(Loc.Instance.Format("Msg_AgentBaselineSaved", now.Count));
        }
        catch (Exception ex) { Log(ex.Message); }
        finally { _agentCheckRunning = false; }
    }
    private AgentManager? _agentManager;
    private AgentManager Agents => _agentManager ??= new AgentManager(_svcManager, _startupManager);

    // Windows' own security page; this app only shows the state, changing it stays there.
    private void OpenWindowsSecurity_Click(object sender, RoutedEventArgs e)
    {
        try { ExplorerLauncher.OpenPage("windowsdefender:"); }
        catch (Exception ex) { Log(ex.Message); }
    }

    private readonly HashSet<(int, DateTime)> _lookAlikesLogged = new();

    /// <summary>One line per look-alike process, the first time it is seen.</summary>
    private void ReportLookAlikes(IReadOnlyList<ProcessEntry> fresh)
    {
        foreach (var p in fresh)
            if (p.LookAlike is { } finding && _lookAlikesLogged.Add((p.Pid, p.StartTime)))
                Log(new ActionResult(false, finding.MessageKey, p.Name, p.Pid, finding.Detail));
    }

    private static AgentProcess Snapshot(ProcessEntry p) => new(p.Pid, p.ParentPid, p.Name, p.ImagePath, p.StartTime);

    /// <param name="startedAt">Taken before the first process is ended: an agent can restart it within milliseconds.</param>
    private void WatchForReturn(IReadOnlyList<AgentProcess> ended, DateTime startedAt)
    {
        foreach (var program in ended.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            _returnWatch.Add(program.Key, program.Select(p => p.Pid), startedAt);
    }

    private async void ReportReturned(IReadOnlyList<ProcessEntry> fresh)
    {
        try
        {
            var running = fresh.Select(Snapshot).ToList();
            var back = _returnWatch.Check(running, DateTime.Now);
            if (back.Count == 0) return;

            var services = await Task.Run(AgentManager.ReadServices);
            if (_closed) return;
            foreach (var (process, after) in back)
            {
                var trace = AgentTracer.Trace(process, running, services, []);
                // Only a service that hosts or started this very process is named as the cause; one that merely shares
                // the folder is a suspect, and the Agents window shows it as such.
                var chain = trace.Parents.Select(p => p.Pid).Append(process.Pid).ToHashSet();
                var service = trace.Services.FirstOrDefault(s => s.Pid > 0 && chain.Contains(s.Pid));
                var seconds = Math.Max(0, (int)Math.Round(after.TotalSeconds));
                // A program's own main process (WebView2, browsers) starts its helpers; the one that matters is the first
                // other program up the chain (SearchHost, WhatsApp, ...), which is what restarted it.
                var starter = trace.Parents.FirstOrDefault(p => !string.Equals(p.Name, process.Name, StringComparison.OrdinalIgnoreCase));
                var times = (_returnHistory ??= new ReturnHistory()).Add(process.Name, service?.DisplayName ?? starter?.Name, DateTime.UtcNow);
                Log(service is not null ? Loc.Instance.Format("Msg_ReturnedService", process.Name, seconds, service.DisplayName)
                    : starter is not null ? Loc.Instance.Format("Msg_ReturnedParent", process.Name, seconds, starter.Name)
                    : Loc.Instance.Format("Msg_ReturnedUnknown", process.Name, seconds));
                if (times >= ReturnHistory.Often)
                    Log(Loc.Instance.Format("Msg_ReturnedOften", process.Name, times));
            }
        }
        catch (Exception ex) { Log(ex.Message); }
    }

    // Only a double-click on a row opens the window; one on a column header sorts, as before.
    private void ProcessRow_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
        {
            if (d is System.Windows.Controls.Primitives.DataGridColumnHeader) return;
            if (d is System.Windows.Controls.DataGridRow) { Agents_Click(sender, e); return; }
        }
    }

    private async void Agents_Click(object sender, RoutedEventArgs e)
    {
        if (ProcessGrid.SelectedItems.Count != 1 || ProcessGrid.SelectedItem is not ProcessEntry entry)
        {
            Log(Loc.Instance["Msg_AgentPickOne"]);
            return;
        }

        var running = _processes.Select(Snapshot).ToList();
        // A helper or a WebView2 engine is restarted by the program that owns it, so that program is what is shown and acted on.
        var picked = Snapshot(entry);
        var target = AgentTracer.RealProgram(picked, running, out var whyKey);
        if (!BeginBusy()) return;
        AgentTrace trace;
        SignatureInfo signature;
        try
        {
            (trace, signature) = await Task.Run(() => (AgentTracer.Trace(target, running, AgentManager.ReadServices(), _startupManager.GetAll()),
                SignatureCheck.Verify(target.ImagePath)));
        }
        catch (Exception ex) { Log(ex.Message); return; }
        finally { EndBusy(); }
        if (_closed) return;

        var blocked = AgentTracer.BlockReason(target.Name, target.ImagePath);
        var stopPlan = AgentManager.BuildPlan(trace, keepOff: false);
        var offPlan = AgentManager.BuildPlan(trace, keepOff: true);
        var canRestrain = blocked is null && !ProtectedItems.IsInteractive(target.Name) && !ProtectedItems.IsSecurityTool(target.Name);

        var rows = DescribeTrace(trace, signature, running, whyKey is null ? null : Loc.Instance.Format(whyKey, picked.Name, target.Name));
        AgentChoice choice;
        while (true)
        {
        choice = AgentDialog.Show(this,
            Loc.Instance.Format("Ag_Title", target.Name),
            blocked is null ? Loc.Instance["Ag_Hint"] : Loc.Instance.Format(blocked, target.Name),
            rows, Loc.Instance["Ag_Actions"], Loc.Instance["Ag_Close"],
            Loc.Instance["Ag_Restrain"], Loc.Instance["Ag_Stop"], Loc.Instance["Ag_KeepOff"],
            canRestrain, blocked is null && !stopPlan.IsEmpty,
            blocked is null && offPlan.Modes.Count + offPlan.Disable.Count > 0);
        if (choice != AgentChoice.Explain) break;
        // The model's opinion is added to the window as one more row, then the same choices are offered again.
        if (!BeginBusy()) break;
        LocalAdvisor.Answer answer;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            answer = await LocalAdvisor.AskAsync(LocalAdvisor.Prompt(trace, signature, Loc.Instance.Language), cts.Token);
        }
        catch (Exception ex) { answer = new LocalAdvisor.Answer(false, ex.Message, null); }
        finally { EndBusy(); }
        if (_closed) return;
        rows.RemoveAll(r => r.Title.StartsWith("🤖", StringComparison.Ordinal));
        rows.Insert(0, answer.Ok
            ? new AgentDialog.Row("🤖 " + Loc.Instance.Format("Ag_ExplainTitle", answer.Model ?? "?"), answer.Text)
            : new AgentDialog.Row("🤖 " + Loc.Instance["Ag_ExplainNoneTitle"], answer.Model is null ? Loc.Instance["Ag_ExplainNone"] : Loc.Instance["Ag_ExplainFailed"]));
        }

        switch (choice)
        {
            case AgentChoice.Restrain: Restrain(target); break;
            case AgentChoice.Stop: await RunAgentPlanAsync(target, stopPlan, "Dlg_AgentStopMessage"); break;
            case AgentChoice.KeepOff: await RunAgentPlanAsync(target, offPlan, "Dlg_AgentKeepOffMessage"); break;
        }
    }

    private static List<AgentDialog.Row> DescribeTrace(AgentTrace trace, SignatureInfo signature,
        IReadOnlyList<AgentProcess>? running = null, string? why = null)
    {
        var rows = new List<AgentDialog.Row>();
        if (why is not null) rows.Add(new(Loc.Instance["Ag_WhyTitle"], why));
        if (running is not null) rows.Add(new(Loc.Instance["Ag_Tree"], string.Join("\n", AgentTracer.Tree(trace.Target, running))));
        rows.AddRange(new List<AgentDialog.Row>
        {
            new(Loc.Instance["Ag_Signature"], (signature.Status switch
            {
                SignatureStatus.Signed => "✔ " + (signature.Signer ?? "?"),
                SignatureStatus.Catalog => "✔ ",
                SignatureStatus.Unknown => "? ",
                SignatureStatus.NotSigned => "▲ ",
                _ => "◆ ",
            }) + (signature.Status == SignatureStatus.Signed ? "" : Loc.Instance[$"Sig_{signature.Status}"])
              + (trace.Target.ImagePath is { } path ? $" · {path}" : "")),
        });
        var chain = trace.Parents.Select(p => p.Pid).Append(trace.Target.Pid).ToHashSet();

        foreach (var s in trace.Services)
        {
            var facts = new List<string> { $"{s.State}, {s.StartMode}" };
            if (s.AutoRestart) facts.Add(Loc.Instance["Ag_AutoRestart"]);
            facts.Add(Loc.Instance[s.Pid > 0 && chain.Contains(s.Pid) ? "Ag_StartsIt" : "Ag_SameFolder"]);
            if (AgentTracer.BlockReason(s) is not null) facts.Add(Loc.Instance["Ag_Protected"]);
            rows.Add(new(Loc.Instance.Format("Ag_Service", s.DisplayName), string.Join(" · ", facts)));
        }
        foreach (var item in trace.Startup)
            rows.Add(new($"{item.SourceDisplay}: {item.Name}",
                Loc.Instance[item.Enabled ? "Ag_StartupOn" : "Ag_StartupOff"] + (item.NoteDisplay.Length > 0 ? " · " + item.NoteDisplay : "")));
        if (trace.Parents.Count > 0)
            rows.Add(new(Loc.Instance["Ag_StartedBy"],
                string.Join(" ← ", trace.Parents.Select(p => $"{p.Name} (PID {p.Pid})").Prepend(trace.Target.Name))));
        if (trace.Services.Count + trace.Startup.Count + trace.Parents.Count == 0) rows.Add(new(Loc.Instance["Ag_NoneTitle"], Loc.Instance["Ag_None"]));

        rows.Add(new(Loc.Instance["Ag_Family"], string.Join(", ", trace.Family
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key))));
        // The hint about laptop features (function keys and so on) matters most right before stopping something.
        foreach (var note in trace.Family.Concat(trace.Parents).Where(p => VendorNotes.NoteKey(p.Name) is not null)
                     .GroupBy(p => VendorNotes.NoteKey(p.Name)!))
            rows.Add(new(string.Join(", ", note.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase)), Loc.Instance[note.Key]));
        return rows;
    }

    private async Task RunAgentPlanAsync(AgentProcess target, AgentManager.Plan plan, string messageKey)
    {
        if (ViewOnlyBlocks()) return;
        var items = plan.Modes.Select(m => $"{m.Service.DisplayName}: {m.Service.StartMode} → {m.Mode}")
            .Concat(plan.Disable.Select(d => $"{d.SourceDisplay}: {d.Name} → {Loc.Instance["Ag_StartupOff"]}"))
            .Concat(plan.Stop.Select(s => Loc.Instance.Format("Ag_Service", s.DisplayName) + " ■"))
            .Concat(plan.End.Select(p => $"{p.Name}  —  PID {p.Pid} ■")).ToList();
        if (!ConfirmDialog.Show(this, Loc.Instance.Format("Ag_Title", target.Name), Loc.Instance[messageKey], items,
                danger: true, Loc.Instance["Dlg_Confirm"], Loc.Instance["Dlg_Cancel"]))
            return;

        if (!BeginBusy()) return;
        try
        {
            if ((plan.Modes.Count > 0 || plan.Disable.Count > 0) && AutoRestorePointCheck.IsChecked == true)
                Log(await CreateRestorePointAsync("BgOptimizer: before keeping a program from starting"));

            var startedAt = DateTime.Now;
            var outcome = await Task.Run(() => Agents.Run(plan));
            foreach (var result in outcome.Results) Log(result);
            if (outcome.Undo is not null) _undoStack.Push(outcome.Undo);
            WatchForReturn(outcome.Ended, startedAt);
        }
        catch (Exception ex) { Log(ex.Message); }
        finally { EndBusy(); }
        RefreshProcesses();
        RefreshStartup();
        RefreshServices();
    }

    // Below normal for every running copy, and by a Windows rule for every copy started later, so it holds however often
    // an agent restarts the program.
    private void Restrain(AgentProcess target)
    {
        if (ViewOnlyBlocks()) return;
        var name = target.Name;
        var ruleBefore = PriorityPersistence.ReadPriority(name);
        var hadEnforced = _enforcedPriorities.TryGetValue(name, out var enforcedBefore);
        var rule = PriorityPersistence.SetPersistent(name, ProcessPriorityClass.BelowNormal);
        Log(rule);
        if (!rule.Ok) return;
        _enforcedPriorities[name] = ProcessPriorityClass.BelowNormal;

        var changed = new List<(int Pid, ProcessPriorityClass Was)>();
        foreach (var p in _processes.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var known = Enum.TryParse<ProcessPriorityClass>(p.Priority, out var was);
            var result = ProcessMonitor.SetPriority(p.Pid, name, ProcessPriorityClass.BelowNormal);
            Log(result);
            if (result.Ok && known) changed.Add((p.Pid, was));
        }
        _undoStack.Push(() =>
        {
            if (hadEnforced) _enforcedPriorities[name] = enforcedBefore; else _enforcedPriorities.Remove(name);
            var undone = ruleBefore is { } old ? PriorityPersistence.SetPersistent(name, old) : PriorityPersistence.ClearPersistent(name);
            foreach (var (pid, was) in changed) ProcessMonitor.SetPriority(pid, name, was, undo: true);
            return undone;
        });
        RefreshProcesses();
    }
}
