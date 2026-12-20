using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using BgOptimizer.Localization;
using BgOptimizer.Models;
using BgOptimizer.Services;
using Xunit;

namespace BgOptimizer.Tests;

/// <summary>
/// Game mode (1.6): on 2026-12-14 Auto-Optimize slowed and trimmed steam, steamwebhelper, gameoverlayui64 and the Radeon
/// software again and again while Euro Truck Simulator 2 ran, because the game's own GPU load had triggered it. These
/// tests pin the rules that stop that: game support is never touched, a running game is recognised and protected,
/// the GPU alone never starts an episode, and an episode that ended waits before the next.
/// </summary>
public class GameProtectionTests
{
    [Theory]
    [InlineData("steam")]
    [InlineData("steamwebhelper")]
    [InlineData("gameoverlayui64.exe")]
    [InlineData("EpicGamesLauncher")]
    [InlineData("EasyAntiCheat_EOS")]        // matched by the "anticheat" fragment too
    [InlineData("AMDRSServ")]
    [InlineData("AMDRSSrcExt")]
    [InlineData("cncmd")]
    [InlineData("NVDisplay.Container")]
    public void GameSupportIsNeverTouched(string name)
    {
        Assert.True(ProtectedItems.IsGameSupport(name));
        Assert.Equal("Msg_ProcessGameSupport", ProtectedItems.NeverTouchMessageKey(name));
        Assert.False(ProcessMonitor.SetPriority(int.MaxValue, name, ProcessPriorityClass.BelowNormal).Ok);
        Assert.False(ProcessMonitor.TrimMemory(int.MaxValue, name).Ok);
        Assert.False(ProcessMonitor.SuspendProcess(int.MaxValue, name).Ok);
    }

    [Theory]
    [InlineData("amdfendrsr")]
    [InlineData("AmdPpkgSvc")]
    [InlineData("amdpmfservice")]
    public void AmdPlatformHelpersAreNeverTouched(string name) =>
        Assert.Equal("Msg_ProcessPlatform", ProtectedItems.NeverTouchMessageKey(name));

    [Theory]
    [InlineData("amdpmfservice")]
    [InlineData("AMD External Events Utility")]
    [InlineData("AMD Crash Defender Service")]
    public void AmdPlatformServicesCannotBeDisabled(string service) => Assert.True(ProtectedItems.IsServiceProtected(service));

    [Fact]
    public void ARunningGameIsProtectedOnlyWhileItRuns()
    {
        const string game = "zz-test-game-eurotrucks";
        try
        {
            Assert.Null(ProtectedItems.NeverTouchMessageKey(game));
            ProtectedItems.SetRunningGames(new[] { game + ".exe" });
            Assert.Equal("Msg_ProcessGame", ProtectedItems.NeverTouchMessageKey(game));
            Assert.False(ProcessMonitor.TrimMemory(int.MaxValue, game).Ok);
        }
        finally { ProtectedItems.SetRunningGames(Array.Empty<string>()); }
        Assert.Null(ProtectedItems.NeverTouchMessageKey(game));
    }

    private static readonly DateTime T0 = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Local);

    private static ProcessEntry P(int pid, string name, int parent = 0, string? path = null, int startMinute = 10) =>
        new() { Pid = pid, Name = name, ParentPid = parent, ImagePath = path, StartTime = T0.AddMinutes(startMinute) };

    [Theory]
    [InlineData(@"D:\SteamLibrary\steamapps\common\Euro Truck Simulator 2\bin\win_x64\eurotrucks2.exe", true)]
    [InlineData(@"C:\Program Files\Epic Games\Fortnite\FortniteClient-Win64-Shipping.exe", true)]
    [InlineData(@"C:\XboxGames\Forza\Content\forza.exe", true)]
    [InlineData(@"C:\Program Files\Notepad++\notepad++.exe", false)]
    [InlineData(null, false)]
    public void GameLibraryFoldersAreRecognised(string? path, bool isGame) => Assert.Equal(isGame, GameDetector.IsGamePath(path));

    [Fact]
    public void AProgramStartedBySteamIsAGameButSteamsOwnHelpersAreNot()
    {
        var steam = P(100, "steam", startMinute: 0);
        var game = P(200, "eurotrucks2", parent: 100);
        var helper = P(300, "steamwebhelper", parent: 100);
        var redist = P(400, "vc_redist.x64", parent: 100);
        var games = GameDetector.MarkGames(new[] { steam, game, helper, redist });

        Assert.Equal(new[] { 200 }, games.Select(g => g.Pid));
        Assert.True(game.IsGame);
        Assert.False(helper.IsGame);
        Assert.False(game.IsHog); // never offered "Restart", whatever its size
    }

    [Fact]
    public void AReusedParentIdDoesNotMakeAGame()
    {
        // The real launcher exited and a new "steam" got its ID after the child had started: not the child's parent.
        var newSteam = P(100, "steam", startMinute: 30);
        var child = P(200, "notepad", parent: 100, startMinute: 10);
        Assert.Empty(GameDetector.MarkGames(new[] { newSteam, child }));
    }

    [Fact]
    public void AWindowCoveringTheWholeMonitorCountsAsFullScreen()
    {
        var monitor = new GameDetector.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        Assert.True(GameDetector.CoversMonitor(new GameDetector.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, monitor));
        Assert.False(GameDetector.CoversMonitor(new GameDetector.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 }, monitor));
    }

    [Fact]
    public void AfterAnEpisodeEndsTheNextWaitsBeforeItMayStart()
    {
        var p = new LoadPressure();
        var busy = new Dictionary<string, double?> { ["cpu"] = 95 };
        var calm = new Dictionary<string, double?> { ["cpu"] = 10 };
        for (var i = 0; i < LoadPressure.SustainedSamples; i++) p.Update(busy, 90);
        Assert.True(p.Active);
        for (var i = 0; i < LoadPressure.SustainedSamples; i++) p.Update(calm, 90);
        Assert.False(p.Active);
        Assert.True(p.CoolingDown);

        // Busy again at once: no new episode while it cools down (this is what flapped every minute before).
        for (var i = 0; i < LoadPressure.RearmSamples; i++) Assert.False(p.Update(busy, 90));
        Assert.False(p.CoolingDown);
        Assert.True(p.Update(busy, 90)); // still busy after the wait: a sustained load may start one again
    }

    [Fact]
    public void AnExplicitResetDoesNotWait()
    {
        var p = new LoadPressure();
        var busy = new Dictionary<string, double?> { ["disk"] = 99 };
        for (var i = 0; i < LoadPressure.SustainedSamples; i++) p.Update(busy, 90);
        p.Reset();
        Assert.False(p.CoolingDown);
        for (var i = 0; i < LoadPressure.SustainedSamples - 1; i++) p.Update(busy, 90);
        Assert.True(p.Update(busy, 90));
    }
}

/// <summary>Overview (1.6): programs grouped with WebView2 by owner, the verdict rules, status line, report, crash summary.</summary>
public class OverviewTests
{
    private static readonly DateTime T0 = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Local);

    private static ProcessEntry P(int pid, string name, long mb, int parent = 0, int startMinute = 10, double cpu = 0) =>
        new()
        {
            Pid = pid, Name = name, ParentPid = parent, StartTime = T0.AddMinutes(startMinute),
            MemoryBytes = mb * 1024 * 1024, CpuPercent = cpu, CpuKnown = true,
        };

    [Fact]
    public void WebView2IsGroupedByTheAppThatOwnsIt()
    {
        var processes = new[]
        {
            P(10, "mantra-player", 80, startMinute: 0),
            P(11, "msedgewebview2", 180, parent: 10, startMinute: 1, cpu: 9),   // browser process of the WebView
            P(12, "msedgewebview2", 880, parent: 11, startMinute: 2, cpu: 14),  // its GPU process
            P(20, "WhatsApp.Root", 300, startMinute: 0),
            P(21, "msedgewebview2", 140, parent: 20, startMinute: 1),
            P(30, "msedge", 500), P(31, "msedge", 400),
        };
        var families = ProcessFamilies.Group(processes);

        var mantra = families.Single(f => f.Owner == "mantra-player");
        Assert.Equal(2, mantra.Count);
        Assert.Equal(1060L * 1024 * 1024, mantra.MemoryBytes);
        Assert.Equal(23, mantra.CpuPercent);
        Assert.Equal("msedgewebview2 → mantra-player", mantra.Display);
        Assert.Equal("Note_WebView2", mantra.NoteKey);
        Assert.Single(families, f => f.Owner == "WhatsApp.Root");
        Assert.Equal(2, families.Single(f => f.Name == "msedge").Count);
        Assert.Equal("msedgewebview2", families[0].Name); // biggest first
    }

    [Fact]
    public void AWebView2WhoseParentStartedLaterHasNoOwner()
    {
        var processes = new[] { P(10, "explorer", 100, startMinute: 30), P(11, "msedgewebview2", 100, parent: 10, startMinute: 5) };
        Assert.Null(ProcessFamilies.Group(processes).Single(f => f.Name == "msedgewebview2").Owner);
    }

    [Theory]
    [InlineData("AsusHotkey", "Note_AsusKeep")]
    [InlineData("AsusSurvey", "Note_AsusReview")]
    [InlineData("ASUSSystemAnalysis", "Note_AsusReview")]
    [InlineData("steamwebhelper", "Note_GameSupport")]
    [InlineData("notepad", null)]
    public void NotesExplainWhatPeopleAskAbout(string name, string? key) => Assert.Equal(key, VendorNotes.NoteKey(name));

    private static MemoryDetails Mem(double totalGb, double availableGb, double commitGb, double limitGb) =>
        new((long)(totalGb * 1073741824), (long)(availableGb * 1073741824), (long)(commitGb * 1073741824), (long)(limitGb * 1073741824), 1L << 30, 280, 120000);

    private static HealthVerdict.Input Input(MemoryDetails? m, IReadOnlyList<ProcessFamily>? families = null,
        IReadOnlyList<CrashGroup>? crashes = null, double uptimeDays = 0.2, string? game = null) =>
        new(m, families ?? Array.Empty<ProcessFamily>(), crashes ?? Array.Empty<CrashGroup>(), TimeSpan.FromDays(uptimeDays), game, false);

    [Fact]
    public void AHealthyLaptopGetsAGoodVerdict()
    {
        var lines = HealthVerdict.Evaluate(Input(Mem(32, 13, 23, 41)));
        Assert.Contains(lines, l => l.Key == "Verdict_RamOk");
        Assert.Contains(lines, l => l.Key == "Verdict_CommitOk");
        Assert.Equal(HealthLevel.Good, HealthVerdict.Overall(lines));
        Assert.Equal("Verdict_HeadGood", HealthVerdict.HeadlineKey(HealthVerdict.Overall(lines)));
    }

    [Fact]
    public void LowMemoryAndHighCommitAreFlagged()
    {
        var lines = HealthVerdict.Evaluate(Input(Mem(8, 0.5, 11, 12)));
        Assert.Contains(lines, l => l is { Key: "Verdict_RamLow", Level: HealthLevel.Bad });
        Assert.Contains(lines, l => l is { Key: "Verdict_CommitHigh", Level: HealthLevel.Bad });
        Assert.Equal(HealthLevel.Bad, HealthVerdict.Overall(lines));

        var tight = HealthVerdict.Evaluate(Input(Mem(8, 1.2, 10, 12)));
        Assert.Contains(tight, l => l is { Key: "Verdict_RamLow", Level: HealthLevel.Warn });
        Assert.Contains(tight, l => l is { Key: "Verdict_CommitHigh", Level: HealthLevel.Warn });
    }

    [Fact]
    public void RepeatedCrashesABusyProgramAndALongUptimeAreMentioned()
    {
        var crashes = new[] { new CrashGroup("eurotrucks2.exe", 14, 3, T0), new CrashGroup("Photos.exe", 2, 0, T0) };
        var busy = new[] { new ProcessFamily("msedgewebview2", "mantra-player", 6, 1L << 30, 23, false, null) };
        var lines = HealthVerdict.Evaluate(Input(Mem(32, 13, 23, 41), busy, crashes, uptimeDays: 9));

        var crash = Assert.Single(lines, l => l.Key == "Verdict_Crashes");
        Assert.Equal("eurotrucks2.exe", crash.Args[0]);
        Assert.Contains(lines, l => l.Key == "Verdict_BusyFamily" && (string)l.Args[0] == "msedgewebview2 → mantra-player");
        Assert.Contains(lines, l => l.Key == "Verdict_Uptime" && (int)l.Args[0] == 9);
        Assert.Equal(HealthLevel.Warn, HealthVerdict.Overall(lines));
    }

    [Fact]
    public void AGameIsNeverReportedAsABusyProgram()
    {
        var game = new[] { new ProcessFamily("eurotrucks2", null, 1, 3L << 30, 60, true, null) };
        var lines = HealthVerdict.Evaluate(Input(Mem(32, 13, 23, 41), game, game: "eurotrucks2"));
        Assert.DoesNotContain(lines, l => l.Key == "Verdict_BusyFamily");
        Assert.Contains(lines, l => l.Key == "Verdict_GameMode");
    }

    private static AutoStatus.State State(bool viewOnly = false, bool byRam = true, bool byLoad = false, string? game = null,
        bool fullScreen = false, int throttled = 0, bool acting = false, bool coolingDown = false) =>
        new(viewOnly, byRam, byLoad, game, fullScreen, throttled, 0, acting, coolingDown, 13.2, 2);

    [Fact]
    public void TheStatusLineSaysWhatTheAutomaticPartIsDoing()
    {
        Assert.Equal("Status_ViewOnly", AutoStatus.Describe(State(viewOnly: true, game: "x")).Key);
        Assert.Equal("Status_Off", AutoStatus.Describe(State(byRam: false)).Key);
        Assert.Equal("Status_Game", AutoStatus.Describe(State(game: "eurotrucks2", acting: true)).Key);
        Assert.Equal("Status_FullScreen", AutoStatus.Describe(State(fullScreen: true)).Key);
        Assert.Equal("Status_Acting", AutoStatus.Describe(State(throttled: 3)).Key);
        Assert.Equal(HealthLevel.Warn, AutoStatus.Describe(State(acting: true)).Level);
        Assert.Equal("Status_CoolingDown", AutoStatus.Describe(State(byLoad: true, coolingDown: true)).Key);
        Assert.Equal("Status_Watching", AutoStatus.Describe(State()).Key);
        Assert.Equal("Status_WatchingLoad", AutoStatus.Describe(State(byRam: false, byLoad: true)).Key);
    }

    [Fact]
    public void CrashesAreCountedPerProgramMostFirst()
    {
        var groups = CrashHistory.Summarize(new[]
        {
            ("eurotrucks2.exe", false, T0), ("EuroTrucks2.exe", false, T0.AddHours(1)), ("eurotrucks2.exe", true, T0),
            ("Photos.exe", false, T0.AddDays(-1)),
        });
        Assert.Equal("eurotrucks2.exe", groups[0].App);
        Assert.Equal((2, 1, 3), (groups[0].Crashes, groups[0].Hangs, groups[0].Total));
        Assert.Equal(T0.AddHours(1), groups[0].Last);
        Assert.Equal(2, groups.Count);
    }

    [Fact]
    public void AMemoryEffectIsTheDifferenceAfterMinusBefore()
    {
        var effect = MemoryEffect.Between(Mem(32, 10, 24, 41), Mem(32, 10.5, 23.75, 41));
        Assert.Equal(512L * 1024 * 1024, effect.AvailableDeltaBytes);
        Assert.Equal(-256L * 1024 * 1024, effect.CommitDeltaBytes);
    }

    [Fact]
    public void TheReportHasEverySectionAndNoUserName()
    {
        var families = ProcessFamilies.Group(new[] { P(10, "mantra-player", 80, startMinute: 0), P(11, "msedgewebview2", 180, parent: 10, startMinute: 1) });
        var report = SystemReport.Build(new SystemReport.Input(
            Now: T0, AppVersion: "1.6.0", OsVersion: "Windows 10.0.26300", ProcessorCount: 24, Uptime: TimeSpan.FromHours(4.5),
            Memory: Mem(32, 13, 23, 41), Baseline: (T0.AddMinutes(-5), Mem(32, 12, 23.5, 41)),
            Status: new VerdictLine(HealthLevel.Good, "Status_Off"),
            Verdict: new[] { new VerdictLine(HealthLevel.Good, "Verdict_RamOk", "13.0", "32.0") },
            Families: families,
            Crashes: new[] { new CrashGroup("eurotrucks2.exe", 14, 3, T0) }));

        Assert.Contains("1.6.0", report);
        Assert.Contains("msedgewebview2 → mantra-player", report);
        Assert.Contains("eurotrucks2.exe", report);
        Assert.Contains("+1", report); // the baseline change (+1,024 MB available)
        Assert.Equal(5, Regex.Matches(report, @"^\[", RegexOptions.Multiline).Count); // status, verdict, memory, programs, crashes
        if (Environment.UserName.Length >= 4) Assert.DoesNotContain(Environment.UserName, report, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>The 1.6 strings exist in every language, with the same placeholders, and are not left in English.</summary>
public class NewStringTests
{
    private static Dictionary<string, Dictionary<string, string>> Table() =>
        (Dictionary<string, Dictionary<string, string>>)typeof(Loc)
            .GetField("Strings", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

    private static readonly string[] Prefixes = { "Ov_", "Status_", "Verdict_", "Note_", "Rep_", "Msg_Game", "Msg_FullScreen", "Msg_Effect", "Msg_Baseline", "Msg_Report", "Msg_TrimSkipped", "Msg_ProcessGame", "Sec_Badge", "Sec_Summary", "Ck_Big", "Ck_Col_Type", "Clean_UpdateCache", "Clean_DeliveryCache", "Clean_AppCache" };

    private static IEnumerable<string> NewKeys() =>
        Table()["en"].Keys.Where(k => Prefixes.Any(k.StartsWith))
            .Concat(new[] { "Tab_Overview", "Set_Built_Games", "Set_LoadOptimizeGpu", "Pw_AmdPmf" });

    // Words that are the same in some language (a borrowed technical term, or a short word spelled alike).
    private static readonly HashSet<string> MayMatch = new() { "Ov_MemCommit", "Ov_ColProgram", "Ov_Status" };

    [Fact]
    public void EveryLanguageHasEveryNewStringWithTheSamePlaceholders()
    {
        var table = Table();
        var keys = NewKeys().ToList();
        Assert.True(keys.Count >= 70, $"only {keys.Count} new keys found");
        static string[] Ph(string s) => Regex.Matches(s, @"\{\d+\}").Select(m => m.Value).OrderBy(v => v).ToArray();
        foreach (var lang in Loc.Languages)
            foreach (var key in keys)
            {
                Assert.True(table[lang.Code].TryGetValue(key, out var text), $"{lang.Code} is missing {key}");
                Assert.False(string.IsNullOrWhiteSpace(text), $"{lang.Code}/{key} is empty");
                Assert.True(Ph(table["en"][key]).SequenceEqual(Ph(text!)), $"{lang.Code}/{key}: placeholders differ");
                var args = Ph(text!).Select((_, i) => (object)$"v{i}").ToArray();
                Assert.DoesNotContain("{", string.Format(text!, args));
                if (lang.Code != "en" && !MayMatch.Contains(key)) Assert.NotEqual(table["en"][key], text);
            }
    }

    [Fact]
    public void EveryVerdictAndStatusKeyTheCodeUsesExists()
    {
        var en = Table()["en"];
        foreach (var key in new[]
                 {
                     "Verdict_GameMode", "Verdict_FullScreen", "Verdict_RamLow", "Verdict_RamOk", "Verdict_CommitHigh", "Verdict_CommitOk",
                     "Verdict_BigFamily", "Verdict_TopFamily", "Verdict_BusyFamily", "Verdict_Crashes", "Verdict_Uptime",
                     "Verdict_HeadGood", "Verdict_HeadWarn", "Verdict_HeadBad", "Status_ViewOnly", "Status_Off", "Status_Game",
                     "Status_FullScreen", "Status_Acting", "Status_CoolingDown", "Status_Watching", "Status_WatchingLoad",
                     "Note_AsusKeep", "Note_AsusReview", "Note_WebView2", "Note_MemoryCompression", "Note_Dwm", "Note_GameSupport",
                     "Msg_ProcessGame", "Msg_ProcessGameSupport", "Msg_GameModeOn", "Msg_FullScreenOn", "Msg_GameModeOff",
                     "Msg_Effect", "Msg_BaselineSet", "Msg_ReportCopied", "Msg_ReportCopyFailed", "Msg_TrimSkippedProtected",
                 })
            Assert.True(en.ContainsKey(key), $"en is missing {key}");
    }
}

/// <summary>
/// Aikido SAST finding "path traversal" in ActionLog (1.6): the log path is only ever the app's own fixed path (the
/// argument exists for tests), but every path the elevated app writes to is now validated, and content is written only
/// through a handle that was checked to be the very file asked for.
/// </summary>
public class SafePathTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bgopt-safe-{Guid.NewGuid():N}");

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\BgOptimizer\actions.log", true)]
    [InlineData(@"C:\Users\x\AppData\Local\BgOptimizer\..\..\Windows\actions.log", false)]
    [InlineData(@"C:\Users\x\AppData\Local\BgOptimizer\.\actions.log", false)]
    [InlineData("C:/Windows/actions.log", false)]
    [InlineData(@"C:\Users\x\actions.log:hidden", false)]
    [InlineData(@"\\server\share\actions.log", false)]
    [InlineData(@"\\?\C:\Windows\actions.log", false)]
    [InlineData(@"\\.\PhysicalDrive0", false)]
    [InlineData(@"actions.log", false)]
    [InlineData(@"C:actions.log", false)]
    [InlineData("", false)]
    public void OnlyPlainLocalPathsAreAccepted(string path, bool ok) => Assert.Equal(ok, SafeAppData.IsPlainLocalPath(path));

    [Fact]
    public void TheLogRefusesATraversalPathAndANonLogFile()
    {
        Directory.CreateDirectory(_root);
        var outside = Path.Combine(_root, "outside.log");
        ActionLog.Write("x", Path.Combine(_root, "sub", "..", "outside.log"));
        ActionLog.Write("x", Path.Combine(_root, "settings.json"));
        Assert.False(File.Exists(outside));
        Assert.False(File.Exists(Path.Combine(_root, "settings.json")));
        Assert.False(ActionLog.IsAcceptablePath(Path.Combine(_root, "a.txt")));
        Assert.True(ActionLog.IsAcceptablePath(Path.Combine(_root, "actions.log")));
    }

    [Fact]
    public void AVerifiedHandleMustBeTheFileThatWasAskedFor()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(_root, "a.log");
        using (var stream = SafeAppData.OpenVerified(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            Assert.NotNull(stream);
            Assert.True(SafeAppData.HandlePointsTo(stream!.SafeFileHandle, file));
            Assert.False(SafeAppData.HandlePointsTo(stream.SafeFileHandle, Path.Combine(_root, "b.log")));
        }
        Assert.True(SafeAppData.AppendText(file, "hello"));
        Assert.Equal("hello", File.ReadAllText(file));
        Assert.True(SafeAppData.WriteAllText(file, "hi"));
        Assert.Equal("hi", File.ReadAllText(file)); // truncated, not appended
        Assert.True(SafeAppData.Delete(file));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void AFileReachedThroughAJunctionIsNeitherWrittenNorDeleted()
    {
        var target = Path.Combine(_root, "protected");
        var link = Path.Combine(_root, "BgOptimizer");
        Directory.CreateDirectory(target);
        var precious = Path.Combine(target, "suspended.json");
        File.WriteAllText(precious, "keep");
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        { CreateNoWindow = true, UseShellExecute = false, Arguments = $"/c mklink /J \"{link}\" \"{target}\"" };
        using (var p = Process.Start(psi)!) p.WaitForExit();
        try
        {
            Assert.True(Directory.Exists(link), "test setup: junction was not created");
            var viaLink = Path.Combine(link, "suspended.json");
            Assert.Null(SafeAppData.OpenVerified(viaLink, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            Assert.False(SafeAppData.WriteAllText(viaLink, "evil"));
            Assert.False(SafeAppData.Delete(viaLink));
            Assert.Equal("keep", File.ReadAllText(precious));

            // Even with the folder check out of the way, the handle check alone catches the redirect.
            using var direct = new FileStream(viaLink, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Assert.False(SafeAppData.HandlePointsTo(direct.SafeFileHandle, viaLink));
        }
        finally { try { Directory.Delete(link); } catch { } }
    }
}

/// <summary>
/// Extension drivers (1.6): AMD ships amdafd.inf both as the audio bus's base driver (25.30, 2025) and as an extension on
/// top of it (26.20, 2026). The Checks tab showed them as two copies of one driver, the newer one "not in use", although
/// Windows uses both together. A base driver and an extension are never copies of each other, and an extension in use counts as in use.
/// </summary>
public class ExtensionDriverTests
{
    [Theory]
    [InlineData("[Version]\r\nSignature=\"$WINDOWS NT$\"\r\nClass = Extension\r\nClassGuid = {e2f84ce7-8efa-411c-aa69-97454ca4cb57}\r\n", true)]
    [InlineData("[Version]\r\nClass=Extension ; adds to the base driver\r\n", true)]
    [InlineData("[Version]\r\nClassGuid={E2F84CE7-8EFA-411C-AA69-97454CA4CB57}\r\n", true)]
    [InlineData("[Version]\r\nClass = System\r\nClassGuid = {4d36e97d-e325-11ce-bfc1-08002be10318}\r\nExtensionId = {x}\r\n", false)]
    [InlineData("", false)]
    public void ExtensionInfsAreRecognised(string inf, bool isExtension) => Assert.Equal(isExtension, DriverStoreScanner.IsExtensionInf(inf));

    private static DriverPackage Pkg(string published, int year, string version, bool extension) =>
        new($"amdafd.inf_amd64_{published}", "amdafd.inf", "amd64", published, new DateTime(year, 1, 1), Version.Parse(version), "AMD", 1000, extension);

    [Fact]
    public void ABaseDriverAndAnExtensionWithTheSameInfNameAreNotDuplicates()
    {
        var packages = new[] { Pkg("oem32.inf", 2025, "25.30.0.1", false), Pkg("oem51.inf", 2026, "26.20.0.1", true) };
        Assert.Empty(DriverStoreScanner.FindDuplicates(packages, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "oem32.inf", "oem51.inf" }));
    }

    [Fact]
    public void TwoCopiesOfAnExtensionAreStillComparedWithEachOther()
    {
        var packages = new[] { Pkg("oem51.inf", 2026, "26.20.0.1", true), Pkg("oem70.inf", 2025, "25.10.0.1", true) };
        var copies = DriverStoreScanner.FindDuplicates(packages, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "oem51.inf" });
        Assert.Equal(DriverCopyStatus.NewestInUse, copies.Single(c => c.Package.PublishedName == "oem51.inf").Status);
        Assert.Equal(DriverCopyStatus.OlderUnused, copies.Single(c => c.Package.PublishedName == "oem70.inf").Status);
    }

    [Fact]
    public void ExtensionListEntriesAreReducedToInfNames()
    {
        var text = "oem51.inf:PCI\\VEN_1002&CC_040300,amdafd_Install,04/14/2026,26.20.0.1\0oem69.inf:PCI\\VEN_1002&DEV_150E,x\0\0";
        var bytes = System.Text.Encoding.Unicode.GetBytes(text);
        Assert.Equal(new[] { "oem51.inf", "oem69.inf" }, DeviceExtensions.ParseInfNames(bytes, bytes.Length));
        var evil = System.Text.Encoding.Unicode.GetBytes("..\\..\\x.inf:y\0");
        Assert.Empty(DeviceExtensions.ParseInfNames(evil, evil.Length));
    }

    [Fact]
    public void TheRealDeviceListCanBeReadWithoutThrowing()
    {
        var inUse = DeviceExtensions.InUseExtensionInfs(); // may be empty on a VM; must never throw
        Assert.All(inUse, n => Assert.EndsWith(".inf", n, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>1.6: what this PC already has (Security tab), busy-moment history, large files, RAM-scaled red, Explorer advice.</summary>
public class AdaptiveAndDiskTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"bgopt-big-{Guid.NewGuid():N}");
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    [Theory]
    [InlineData("Stopped", "Disabled", PostureState.Done)]
    [InlineData("Stopped", "Manual", PostureState.Done)]
    [InlineData("Running", "Manual", PostureState.Open)]
    [InlineData("Stopped", "Auto", PostureState.Open)]
    [InlineData("Unknown", "Unknown", PostureState.Unknown)]
    public void WinRmIsDoneOnlyWhenItIsStoppedAndWillNotStartItself(string status, string mode, PostureState expected) =>
        Assert.Equal(expected, SecurityPosture.WinRm(status, mode));

    [Fact]
    public void FirewallAndSmbPosture()
    {
        Assert.Equal(PostureState.Done, SecurityPosture.Firewall(true, true, true));
        Assert.Equal(PostureState.Open, SecurityPosture.Firewall(true, false, null));
        Assert.Equal(PostureState.Unknown, SecurityPosture.Firewall(true, null, true));
        Assert.Equal(PostureState.Done, SecurityPosture.Smb(true));
        Assert.Equal(PostureState.Open, SecurityPosture.Smb(false));
        Assert.Equal("Sec_BadgeDone", SecurityPosture.BadgeKey(PostureState.Done));
    }

    [Fact]
    public void TheVerdictCountsOnlyWhatThisPcStillLacks()
    {
        var done = HealthVerdict.Evaluate(new HealthVerdict.Input(null, Array.Empty<ProcessFamily>(), Array.Empty<CrashGroup>(), TimeSpan.Zero, null, false,
            SecurityOpenKeys: Array.Empty<string>()));
        Assert.Contains(done, l => l is { Key: "Verdict_SecurityOk", Level: HealthLevel.Good });
        var open = HealthVerdict.Evaluate(new HealthVerdict.Input(null, Array.Empty<ProcessFamily>(), Array.Empty<CrashGroup>(), TimeSpan.Zero, null, false,
            SecurityOpenKeys: new[] { "Sec_Smb" }));
        Assert.Contains(open, l => l is { Key: "Verdict_SecurityOpen", Level: HealthLevel.Warn });
        var unread = HealthVerdict.Evaluate(new HealthVerdict.Input(null, Array.Empty<ProcessFamily>(), Array.Empty<CrashGroup>(), TimeSpan.Zero, null, false));
        Assert.DoesNotContain(unread, l => l.Key.StartsWith("Verdict_Security"));
    }

    [Fact]
    public void ABigExplorerGetsTheRestartAdvice()
    {
        var families = new[] { new ProcessFamily("explorer", null, 1, 700L * 1024 * 1024, 1, false, null) };
        var lines = HealthVerdict.Evaluate(new HealthVerdict.Input(null, families, Array.Empty<CrashGroup>(), TimeSpan.Zero, null, false));
        Assert.Contains(lines, l => l.Key == "Verdict_ExplorerBig");
    }

    [Fact]
    public void ABusyMomentIsRecordedAfterTwoBusyRefreshesAtMostOnceAMinute()
    {
        var history = new SpikeHistory();
        var t = new DateTime(2026, 12, 20, 18, 0, 0);
        IReadOnlyList<ProcessFamily> Families() => new[]
        {
            new ProcessFamily("msedgewebview2", "mantra-player", 6, 1L << 30, 41, false, null),
            new ProcessFamily("explorer", null, 1, 400L << 20, 3, false, null),
        };
        Assert.Null(history.Feed(t, 90, 50, Families));
        var spike = history.Feed(t.AddSeconds(5), 92, 50, Families);
        Assert.NotNull(spike);
        Assert.Equal("msedgewebview2 → mantra-player", spike!.Culprit);
        Assert.False(spike.IsMemory);
        Assert.Null(history.Feed(t.AddSeconds(10), 95, 50, Families));           // within the minute
        Assert.NotNull(history.Feed(t.AddSeconds(70), 95, 50, Families));         // a minute later
        Assert.Null(history.Feed(t.AddSeconds(75), 20, 50, Families));            // calm breaks the streak
        Assert.Null(history.Feed(t.AddSeconds(80), 20, 5, Families));
        var mem = history.Feed(t.AddSeconds(85), 20, 5, Families);
        Assert.True(mem!.IsMemory);
        Assert.Equal(3, history.Items.Count);
        Assert.Same(mem, history.Items[0]); // newest first
    }

    [Fact]
    public void LargeFilesAreTheBiggestFirstAndSmallOnesAreLeftOut()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllBytes(Path.Combine(_root, "small.bin"), new byte[1_000]);
        File.WriteAllBytes(Path.Combine(_root, "big.iso"), new byte[300_000]);
        File.WriteAllBytes(Path.Combine(_root, "sub", "bigger.vhdx"), new byte[500_000]);
        File.WriteAllBytes(Path.Combine(_root, "sub", "mid.zip"), new byte[200_000]);

        var found = LargeFileFinder.Find(new[] { _root, _root }, minBytes: 100_000, max: 2, CancellationToken.None);
        Assert.Equal(new[] { "bigger.vhdx", "big.iso" }, found.Select(f => Path.GetFileName(f.Path)));
        var rows = BgOptimizer.Models.CheckRows.ForLargeFiles(found);
        Assert.Equal("VHDX", rows[0].Type);
        Assert.Equal(500_000, rows[0].Bytes);
    }

    [Theory]
    [InlineData(8L, 200L * 1024 * 1024, 400L * 1024 * 1024)]       // small laptop: as before
    [InlineData(32L, 655L * 1024 * 1024, 1310L * 1024 * 1024)]     // 32 GB: about 2% / 4%
    public void RedIsRelativeToTheInstalledRam(long gb, long warnAtLeast, long dangerAtLeast)
    {
        var installed = gb * 1024 * 1024 * 1024;
        Assert.InRange(BgOptimizer.Converters.SeverityRules.WarnFor(installed), warnAtLeast, warnAtLeast + 2L * 1024 * 1024);
        Assert.InRange(BgOptimizer.Converters.SeverityRules.DangerFor(installed), dangerAtLeast, dangerAtLeast + 2L * 1024 * 1024);
    }

    [Fact]
    public void NewCleanupGroupsStartUntickedAndAvoidGameFiles()
    {
        var byId = CleanupService.Targets().ToDictionary(t => t.Id);
        foreach (var id in new[] { "UpdateCache", "DeliveryCache", "AppCache" }) Assert.False(byId[id].SelectedByDefault);
        Assert.Equal(10, byId["UpdateCache"].MinAgeDays);
        Assert.All(byId["AppCache"].Roots(), r => Assert.DoesNotContain("steamapps", r, StringComparison.OrdinalIgnoreCase));
        Assert.All(byId["AppCache"].Roots(), r => Assert.Contains("Cache", r, StringComparison.OrdinalIgnoreCase));
    }
}
