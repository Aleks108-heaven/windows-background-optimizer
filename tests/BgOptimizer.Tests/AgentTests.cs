using System.Diagnostics;
using System.IO;
using BgOptimizer.Models;
using BgOptimizer.Services;
using Xunit;

namespace BgOptimizer.Tests;

/// <summary>Who starts a program, what may be done about it, and noticing that it came back. No real service or program is changed.</summary>
public class AgentTests
{
    private static readonly string Pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static readonly string Win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly DateTime T0 = new(2026, 12, 25, 12, 0, 0);

    private static AgentProcess P(int pid, int parent, string name, string? folder, int second = 0) =>
        new(pid, parent, name, folder is null ? null : Path.Combine(folder, name + ".exe"), T0.AddSeconds(second));

    private static AgentService S(string name, int pid, string? exe, string state = "Running", string mode = "Auto", bool restart = true) =>
        new(name, name, pid, exe, state, mode, restart);

    private static readonly string Cc = Path.Combine(Pf, "Vendor", "Cleaner 7");

    private static AgentTrace CleanerTrace() => AgentTracer.Trace(P(20, 9, "Cleaner", Cc, 5),
        [P(9, 1, "explorer", Win), P(10, 8, "Cleaner_service", Cc), P(20, 9, "Cleaner", Cc, 5), P(30, 9, "Other", Path.Combine(Pf, "Vendor", "Other"))],
        [S("Cleaner7", 10, Path.Combine(Cc, "Cleaner_service.exe"), mode: "Manual"), S("OtherSvc", 31, Path.Combine(Pf, "Vendor", "Other", "svc.exe"))],
        [new StartupEntry { Name = "Clean", TargetPath = Path.Combine(Cc, "Cleaner.exe"), Enabled = true, Source = StartupSource.ScheduledTask },
         new StartupEntry { Name = "Else", TargetPath = Path.Combine(Pf, "Else", "e.exe"), Enabled = true }]);

    [Fact]
    public void AServiceInTheSameFolderIsFoundEvenWhenItIsNotTheParent()
    {
        var t = CleanerTrace();
        Assert.Equal("Cleaner7", Assert.Single(t.Services).Name);
        Assert.Equal("Clean", Assert.Single(t.Startup).Name);
        Assert.Empty(t.Parents); // explorer starts everything, so it is not named
        Assert.Equal(new[] { "Cleaner", "Cleaner_service" }, t.Family.Select(p => p.Name));
    }

    [Fact]
    public void AServiceThatStartedItFromAnotherFolderIsFoundThroughTheParentChain()
    {
        var host = P(10, 2, "AppService", Path.Combine(Pf, "A"));
        var survey = P(20, 10, "Survey", Path.Combine(Pf, "B"), 3);
        var t = AgentTracer.Trace(survey, [host, survey], [S("AppSvc", 10, host.ImagePath)], []);
        Assert.Equal("AppService", Assert.Single(t.Parents).Name);
        Assert.Equal("AppSvc", Assert.Single(t.Services).Name);
        Assert.Equal("Survey", Assert.Single(t.Family).Name); // the parent is another program: it is not ended itself
    }

    [Fact]
    public void AReusedParentIdAndAParentLoopAreNotFollowed()
    {
        var child = P(20, 10, "a", Path.Combine(Pf, "A"), 5);
        Assert.Empty(AgentTracer.Parents(child, [P(10, 1, "younger", null, 9), child]));
        var x = P(20, 10, "a", null); var y = P(10, 20, "b", null);
        Assert.Single(AgentTracer.Parents(x, [x, y]));
    }

    [Fact]
    public void SharedFoldersNeverLinkUnrelatedPrograms()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var folder in new[] { Pf, @"C:\", Win, Path.Combine(Win, "System32"), Path.Combine(profile, "Downloads"),
                     Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
            Assert.Null(AgentTracer.ProgramFolder(Path.Combine(folder, "x.exe")));
        Assert.Null(AgentTracer.ProgramFolder(@"\\server\share\app\x.exe"));
        Assert.Null(AgentTracer.ProgramFolder(null));
        Assert.Equal(Path.Combine(Pf, "AMD", "CNext"), AgentTracer.ProgramFolder(Pf + @"\AMD\CNext\\cncmd.exe"));
        Assert.False(AgentTracer.SameProgram(Path.Combine(Pf, "App"), Path.Combine(Pf, "App2", "x.exe")));
        Assert.True(AgentTracer.SameProgram(Path.Combine(Pf, "Vendor", "App"), Path.Combine(Pf, "Vendor", "App", "agent", "x.exe")));
        // A program straight in a vendor's top folder must not pull in everything that vendor installed.
        Assert.False(AgentTracer.SameProgram(Path.Combine(Pf, "ASUS"), Path.Combine(Pf, "ASUS", "Hotkey", "AsusHotkey.exe")));
        Assert.False(AgentTracer.SameProgram(Path.Combine(Pf, "ASUS", "Survey"), Path.Combine(Pf, "ASUS", "svc.exe")));
        Assert.True(AgentTracer.SameProgram(Path.Combine(Pf, "ASUS"), Path.Combine(Pf, "ASUS", "svc.exe")));
    }

    [Fact]
    public void ARunningManualServiceNeedsDisabledAndAnAutomaticOneOnlyManual()
    {
        Assert.Equal("Disabled", AgentTracer.CalmerStartMode(S("a", 1, null, mode: "Manual")));
        Assert.Equal("Manual", AgentTracer.CalmerStartMode(S("a", 1, null, mode: "Auto")));
        Assert.Null(AgentTracer.CalmerStartMode(S("a", 0, null, "Stopped", "Manual")));
        Assert.Null(AgentTracer.CalmerStartMode(S("a", 0, null, "Stopped", "Disabled")));
    }

    [Fact]
    public void StopNowChangesNoSettingsAndKeepOffDoes()
    {
        var stop = AgentManager.BuildPlan(CleanerTrace(), keepOff: false);
        Assert.Empty(stop.Modes);
        Assert.Empty(stop.Disable);
        Assert.Single(stop.Stop);
        Assert.Equal(2, stop.End.Count);

        var off = AgentManager.BuildPlan(CleanerTrace(), keepOff: true);
        Assert.Equal("Disabled", Assert.Single(off.Modes).Mode);
        Assert.Equal("Clean", Assert.Single(off.Disable).Name);
    }

    [Fact]
    public void ProtectedProgramsServicesAndStartupEntriesAreNeverInAPlan()
    {
        var av = Path.Combine(Pf, "Malwarebytes");
        var target = P(5, 1, "mbam", av);
        var service = S("MBAMService", 6, Path.Combine(av, "MBAMService.exe"));
        var startup = new StartupEntry { Name = "mb", Enabled = true, TargetPath = Path.Combine(av, "mbam.exe"), Lock = StartupLock.SecurityTool };
        var t = AgentTracer.Trace(target, [target, P(6, 1, "MBAMService", av)], [service], [startup]);
        Assert.Single(t.Services); // shown ...
        Assert.True(AgentManager.BuildPlan(t, keepOff: true).IsEmpty); // ... but never touched

        Assert.NotNull(AgentTracer.BlockReason("svchost", null));
        Assert.NotNull(AgentTracer.BlockReason("BgOptimizer", null));
        Assert.NotNull(AgentTracer.BlockReason("ollama", null));
        Assert.NotNull(AgentTracer.BlockReason("MsSense", Path.Combine(Pf, "Windows Defender Advanced Threat Protection", "MsSense.exe")));
        Assert.NotNull(AgentTracer.BlockReason(S("Audiosrv", 1, Path.Combine(Pf, "x", "y.exe"))));
        Assert.NotNull(AgentTracer.BlockReason(S("unknown", 1, null)));
        Assert.Null(AgentTracer.BlockReason("Cleaner", Path.Combine(Cc, "Cleaner.exe")));
    }

    [Fact]
    public void AProcessOfAServiceThatMustStayIsNotEnded()
    {
        var folder = Path.Combine(Pf, "V");
        var a = P(5, 1, "tool", folder); var b = P(6, 1, "host", folder);
        var t = AgentTracer.Trace(a, [a, b], [S("Power", 6, b.ImagePath)], []);
        Assert.Equal(5, Assert.Single(AgentManager.BuildPlan(t, false).End).Pid);
    }

    [Fact]
    public void FailureActionsAreReadAsWindowsStoresThem()
    {
        static byte[] Make(params int[] v) => v.SelectMany(BitConverter.GetBytes).ToArray();
        Assert.True(AgentTracer.RestartsAfterFailure(Make(86400, 0, 0, 2, 20, 1, 60000, 0, 0)));
        Assert.False(AgentTracer.RestartsAfterFailure(Make(86400, 0, 0, 1, 20, 0, 0)));     // "take no action"
        Assert.False(AgentTracer.RestartsAfterFailure(Make(86400, 0, 0, 0, 20, 1, 60000))); // no actions counted
        Assert.True(AgentTracer.RestartsAfterFailure(Make(0, 0, 0, -1, 20, 1, 0)));         // an absurd count stays inside the data
        Assert.False(AgentTracer.RestartsAfterFailure(new byte[7]));
        Assert.False(AgentTracer.RestartsAfterFailure(null));
    }

    [Fact]
    public void AProgramThatComesBackIsReportedOnce()
    {
        var w = new ReturnWatch();
        w.Add("agent", [5], T0);
        Assert.Empty(w.Check([], T0.AddSeconds(1)));
        var (process, after) = Assert.Single(w.Check([P(9, 1, "Agent", null, 3)], T0.AddSeconds(5)));
        Assert.Equal(9, process.Pid);
        Assert.Equal(3, after.TotalSeconds);
        Assert.Empty(w.Check([P(9, 1, "agent", null, 3)], T0.AddSeconds(10)));
    }

    [Fact]
    public void AnAgentThatRestartsItAtOnceIsNoticed()
    {
        var w = new ReturnWatch();
        w.Add("agent", [5], T0); // T0 is just before the process was ended
        Assert.Single(w.Check([new AgentProcess(9, 1, "agent", null, T0.AddMilliseconds(40))], T0.AddSeconds(5)));
    }

    [Fact]
    public void ClosingOneOfManyOrOpeningItMuchLaterIsNotAReturn()
    {
        var w = new ReturnWatch();
        w.Add("browser", [5], T0);
        Assert.Empty(w.Check([P(4, 1, "browser", null, -60), P(9, 1, "browser", null, 1)], T0.AddSeconds(5)));

        w.Add("agent", [5], T0);
        Assert.Empty(w.Check([P(5, 1, "agent", null, -60)], T0.AddSeconds(1))); // still closing
        Assert.Empty(w.Check([P(9, 1, "agent", null, 200)], T0.AddSeconds(201)));
    }

    [Fact]
    public void RunEndsOnlyThePlannedProcessAndNeverAReusedId()
    {
        using var ping = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            var manager = new AgentManager(new SvcManager(), new StartupManager());
            AgentManager.Plan Plan(DateTime start) => new([], [], [], [new AgentProcess(ping.Id, 0, ping.ProcessName, null, start)]);

            manager.Run(Plan(ping.StartTime.AddSeconds(-30))); // same ID and name, another start time: a different process
            Assert.False(ping.HasExited);

            var outcome = manager.Run(Plan(ping.StartTime));
            Assert.True(ping.WaitForExit(5000));
            Assert.Single(outcome.Ended);
            Assert.Null(outcome.Undo);
        }
        finally { if (!ping.HasExited) ping.Kill(); }
    }

    [Fact]
    public void ReadingTheRealServicesWorksWithoutChangingAnything()
    {
        var services = AgentManager.ReadServices();
        Assert.Contains(services, s => s.Name.Equals("Winmgmt", StringComparison.OrdinalIgnoreCase) && s.Pid > 0);
    }

    [Fact]
    public void AccessDeniedAsAdministratorSaysWhereToChangeItInstead()
    {
        Assert.Equal("Msg_TweakBlocked_Widgets", TweakManager.FailureResult("Widgets", new UnauthorizedAccessException()).MessageKey);
        Assert.Equal("Msg_TweakBlocked", TweakManager.FailureResult("GameDvr", new UnauthorizedAccessException()).MessageKey);
        Assert.Equal("Msg_SecurityFailed", TweakManager.FailureResult("Widgets", new IOException("x")).MessageKey);
    }

    [Fact]
    public void AWebViewHelperLeadsToTheAppThatHostsItAndABrowserHelperToItsMainProcess()
    {
        var wa = P(10, 2, "WhatsApp", Path.Combine(Pf, "WhatsApp"));
        var main = P(20, 10, "msedgewebview2", Path.Combine(Pf, "EdgeWebView"), 1);
        var gpu = P(21, 20, "msedgewebview2", Path.Combine(Pf, "EdgeWebView"), 2);
        var all = new[] { wa, main, gpu, P(22, 20, "msedgewebview2", null, 2) };
        Assert.Equal(10, AgentTracer.RealProgram(gpu, all, out var why).Pid);
        Assert.Equal("Ag_WhyWebView", why);
        Assert.Equal(10, AgentTracer.RealProgram(main, all, out _).Pid);

        var chrome = P(30, 9, "chrome", null); var tab = P(31, 30, "chrome", null, 1);
        Assert.Equal(30, AgentTracer.RealProgram(tab, [chrome, tab], out why).Pid);
        Assert.Equal("Ag_WhyMain", why);
        Assert.Equal(10, AgentTracer.RealProgram(wa, all, out why).Pid);
        Assert.Null(why);
    }

    [Fact]
    public void TheTreeShowsParentsTheProgramAndItsHelpersCounted()
    {
        var wa = P(10, 2, "WhatsApp", null);
        var main = P(20, 10, "msedgewebview2", null, 1);
        var all = new[] { wa, main, P(21, 20, "msedgewebview2", null, 2), P(22, 20, "msedgewebview2", null, 2), P(23, 20, "crashpad", null, 2) };
        var tree = AgentTracer.Tree(wa, all);
        Assert.Equal("● WhatsApp  (PID 10)", tree[0]);
        Assert.Contains("└─ msedgewebview2  (PID 20)", tree);
        Assert.Contains(tree, l => l.EndsWith("msedgewebview2 ×2"));
        Assert.Contains(tree, l => l.Contains("crashpad"));
    }

    [Fact]
    public void AVendorTweakIsOnlyOfferedWhereItsServiceExists()
    {
        var fake = new TweakManager.Tweak("X", true, new TweakManager.RegValue(Microsoft.Win32.RegistryHive.LocalMachine,
            @"SYSTEM\CurrentControlSet\Services\NoSuchService_BgOptTest", "Start", 3, 2)) { OnlyWhereKeyExists = true };
        Assert.False(TweakManager.IsAvailable(fake));
        Assert.Equal("Msg_TweakNotHere", new TweakManager().Set(fake, true).Result.MessageKey); // refused before any write
        using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
        Assert.Null(hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\NoSuchService_BgOptTest"));
        Assert.True(TweakManager.IsAvailable(TweakManager.Get("Hags"))); // GraphicsDrivers exists on every Windows
        Assert.All(TweakManager.Groups.Single(g => g.Group == "Hardware").Ids, id => Assert.True(TweakManager.Get(id).OnlyWhereKeyExists));
    }

    [Fact]
    public void OnlyAgentsAddedSinceTheLastCheckAreReportedAndNothingTheFirstTime()
    {
        var svc = new[] { S("A", 1, @"C:\a.exe"), S("B", 2, @"C:\b.exe") };
        var run = new[] { new StartupEntry { Name = "Up", Command = "x", TargetPath = @"C:\u.exe", Source = StartupSource.RegistryRunHkcu } };
        var now = AgentWatch.Items(run, svc).ToList();
        Assert.Empty(AgentWatch.NewSince(null, now)); // first run: remember, report nothing
        var known = now.Take(2).Select(i => i.Key).ToHashSet();
        var added = Assert.Single(AgentWatch.NewSince(known, now));
        Assert.Equal("B", added.Name);
        // A service whose program changed is new as well (same name, other file).
        var moved = AgentWatch.Items([], [S("A", 1, @"C:\evil\a.exe")]);
        Assert.Single(AgentWatch.NewSince(now.Select(i => i.Key).ToHashSet(), moved));
    }

    [Fact]
    public void AProgramThatKeepsComingBackIsCountedOverSevenDays()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bgopt-returns-{Guid.NewGuid():N}.json");
        try
        {
            var h = new ReturnHistory(path);
            Assert.Equal(1, h.Add("Agent", "Svc", T0));
            Assert.Equal(2, h.Add("agent", "Svc", T0.AddDays(1)));
            Assert.Equal(1, h.Add("Other", null, T0.AddDays(1)));
            Assert.Equal(1, h.Add("Agent", "Svc", T0.AddDays(9))); // the older ones are past 7 days
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TheNetworkTablesAreReadAndAListenerOfOursIsFoundWithItsPort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var mine = NetworkConnections.Read().Where(c => c.Pid == Environment.ProcessId).ToList();
            var row = Assert.Single(mine, c => c.Protocol == "TCP" && c.Local == $"127.0.0.1:{port}");
            Assert.Equal("LISTEN", row.State);
            Assert.Equal("Net_Note_Local", row.NoteKey);
        }
        finally { listener.Stop(); }
        Assert.Equal("Net_Note_AllNetworks", NetworkConnections.Classify(2, new System.Net.IPEndPoint(System.Net.IPAddress.Any, 445)));
        Assert.Equal("Net_Note_Remote", NetworkConnections.Classify(5, new System.Net.IPEndPoint(System.Net.IPAddress.Parse("192.168.1.5"), 50000)));
    }

    [Fact]
    public void TheWeekAndTheReportAreBuiltFromWhatTheAppKnows()
    {
        var returns = new[] { new ReturnHistory.Entry("A", "S", T0), new ReturnHistory.Entry("a", "S", T0), new ReturnHistory.Entry("B", null, T0) };
        var week = AnalysisReport.Summarize(returns, [new CrashGroup("x", 2, 1, T0)], [], T0);
        Assert.Equal(3, week.Returns);
        Assert.Equal("A ×2", week.ReturnedMost[0]);
        Assert.Equal((2, 1), (week.Crashes, week.Hangs));

        var json = AnalysisReport.Build(week, null, [], [], [], returns, [], [S("Svc", 1, @"C:\x\svc.exe"), S("Shared", 2, @"C:\Windows\System32\svchost.exe")],
            [], new ProtectionSnapshot(1, "C:", null, new DefenderStatus("Normal", true, true, T0)), []);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal(1, doc.RootElement.GetProperty("Services").GetArrayLength()); // svchost-hosted ones are left out
        Assert.Equal(3, doc.RootElement.GetProperty("Week").GetProperty("Returns").GetInt32());
    }

    [Fact]
    public void TheLocalModelsAnswersAreReadAndOnlyTheAnswerIsShown()
    {
        var ollama = System.Text.Json.Nodes.JsonNode.Parse("""{"models":[{"name":"llama3.2:3b"},{"name":"qwen3:4b"}]}""");
        Assert.Equal("llama3.2:3b", LocalAdvisor.OllamaModels(ollama).First());
        var lm = System.Text.Json.Nodes.JsonNode.Parse("""{"data":[{"id":"text-embedding-nomic"},{"id":"gemma-3-4b"}]}""");
        Assert.Equal("gemma-3-4b", LocalAdvisor.OpenAiModels(lm).First()); // embedding models cannot answer
        Assert.Empty(LocalAdvisor.OllamaModels(System.Text.Json.Nodes.JsonNode.Parse("{}")));
        Assert.Equal("Safe to stop.", LocalAdvisor.Clean("<think>long reasoning</think>\n Safe to stop. "));
        Assert.Equal(3001, LocalAdvisor.Clean(new string('x', 5000)).Length);

        var prompt = LocalAdvisor.Prompt(CleanerTrace(), new SignatureInfo(SignatureStatus.Signed, "Gen Digital Inc."), "uk");
        Assert.Contains("'uk'", prompt);
        Assert.Contains("Cleaner7", prompt);
        Assert.Contains("Gen Digital Inc.", prompt);
    }

    [Fact]
    public void AChangedCommandAndAServiceDllAreSeenAndAnOlderListIsReplacedQuietly()
    {
        StartupEntry Run(string cmd) => new() { Name = "Up", Command = cmd, TargetPath = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", Source = StartupSource.RegistryRunHkcu };
        var before = AgentWatch.Items([Run("powershell.exe -File a.ps1")], []).Select(i => i.Key).ToHashSet();
        var after = AgentWatch.Items([Run("powershell.exe -enc AAAA")], []).ToList();
        var changed = Assert.Single(AgentWatch.NewSince(before, after));
        Assert.Null(changed.Path);                       // a script host: its Microsoft signature says nothing about the script
        Assert.Contains("-enc AAAA", changed.Command);

        var svc = S("Svc", 1, @"C:\Windows\System32\svchost.exe") with { CommandLine = @"C:\Windows\system32\svchost.exe -k netsvcs", ServiceDll = @"C:\evil\x.dll" };
        var item = Assert.Single(AgentWatch.Items([], [svc]));
        Assert.Equal(@"C:\evil\x.dll", item.Path);     // the DLL is what gets checked
        var swapped = AgentWatch.Items([], [svc with { ServiceDll = @"C:\evil\y.dll" }]);
        Assert.Single(AgentWatch.NewSince(new HashSet<string> { item.Key }, swapped));

        Assert.Empty(AgentWatch.NewSince(new HashSet<string> { "service|old|format" }, after)); // older format: re-remembered, not reported
        Assert.False(AgentWatch.IsCurrent(new HashSet<string> { "service|old|format" }));
    }

    [Fact]
    public void TheRememberedListHoldsHashesEveryTaskActionAndOnlyTheRealSvchost()
    {
        var run = new StartupEntry { Name = "Up", Command = @"C:\x\a.exe --token=SECRET123", TargetPath = @"C:\x\a.exe", Source = StartupSource.RegistryRunHkcu };
        var key = Assert.Single(AgentWatch.Items([run], [])).Key;
        Assert.StartsWith(AgentWatch.Version, key);
        Assert.DoesNotContain("secret", key, StringComparison.OrdinalIgnoreCase);

        StartupEntry Task(string actions) => new() { Name = "T", Command = @"\T", TargetPath = @"C:\x\a.exe", Arguments = actions, ActionCount = actions.Split(" ; ").Length, Source = StartupSource.ScheduledTask };
        var before = AgentWatch.Items([Task(@"C:\x\a.exe ; C:\x\b.exe")], []).Select(i => i.Key).ToHashSet();
        Assert.Single(AgentWatch.NewSince(before, AgentWatch.Items([Task(@"C:\x\a.exe ; C:\evil\c.exe")], []))); // second action changed

        var fake = S("Svc", 1, @"C:\Users\Public\svchost.exe") with { ServiceDll = @"C:\x\y.dll" };
        Assert.Equal(@"C:\Users\Public\svchost.exe", Assert.Single(AgentWatch.Items([], [fake])).Path); // judged itself, not by a DLL
    }

    [Fact]
    public void AScriptsContentIsPartOfWhatIsRemembered()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bgopt-{Guid.NewGuid():N}.cmd");
        try
        {
            File.WriteAllText(path, "echo one");
            var a = StartupManager.ContentHash(path);
            File.WriteAllText(path, "echo two");
            Assert.NotEqual(a, StartupManager.ContentHash(path));
            Assert.StartsWith("sha256:", a);
        }
        finally { File.Delete(path); }
    }
}
