using System.Diagnostics;
using System.IO;
using BgOptimizer.Models;
using BgOptimizer.Services;
using Xunit;

namespace BgOptimizer.Tests;

/// <summary>Signatures as Windows checks them, and look-alike processes. Only copies in a temporary folder are changed or run.</summary>
public class SignatureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bgopt-sig-{Guid.NewGuid():N}");
    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
    private static string SignedExe => Environment.ProcessPath!; // the test host (dotnet / testhost), signed by Microsoft

    public SignatureTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        LookAlike.ClearForTests();
        try { Directory.Delete(_dir, recursive: true); } catch { /* a just-killed copy may hold its file a moment longer */ }
    }

    [Fact]
    public void WindowsOwnFilesAndASignedProgramAreValid()
    {
        Assert.True(SignatureCheck.Verify(Path.Combine(System32, "cmd.exe")).IsValid);
        Assert.True(SignatureCheck.Verify(Path.Combine(System32, "ping.exe")).IsValid);
        var signed = SignatureCheck.Verify(SignedExe);
        Assert.Equal(SignatureStatus.Signed, signed.Status);
        Assert.Contains("Microsoft", signed.Signer);
    }

    [Fact]
    public void AnUnsignedFileIsNotSigned()
    {
        var path = Path.Combine(_dir, "plain.exe");
        File.WriteAllBytes(path, new byte[] { 0x4D, 0x5A, 1, 2, 3 });
        Assert.Equal(SignatureStatus.NotSigned, SignatureCheck.Verify(path).Status);
    }

    [Fact]
    public void ASignedFileChangedAfterSigningIsCaught()
    {
        var path = Path.Combine(_dir, "changed.exe");
        File.Copy(SignedExe, path);
        var bytes = File.ReadAllBytes(path);
        bytes[bytes.Length / 3] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        Assert.Equal(SignatureStatus.Changed, SignatureCheck.Verify(path).Status);
    }

    [Fact]
    public void NetworkMissingAndEmptyPathsAreNeverOpened()
    {
        Assert.Equal(SignatureStatus.Unknown, SignatureCheck.Verify(@"\\server\share\x.exe").Status);
        Assert.Equal(SignatureStatus.Unknown, SignatureCheck.Verify(Path.Combine(_dir, "missing.exe")).Status);
        Assert.Equal(SignatureStatus.Unknown, SignatureCheck.Verify(null).Status);
    }

    [Theory]
    [InlineData(0x800B0100u, SignatureStatus.NotSigned)]
    [InlineData(0x80096010u, SignatureStatus.Changed)]
    [InlineData(0x800B0109u, SignatureStatus.Untrusted)]
    [InlineData(0x800B0111u, SignatureStatus.Untrusted)]
    [InlineData(0x80070005u, SignatureStatus.Unknown)] // access denied is "cannot tell", never "bad"
    public void WindowsAnswersAreReadCorrectly(uint code, SignatureStatus expected) =>
        Assert.Equal(expected, SignatureCheck.Classify(unchecked((int)code)));

    private static SignatureInfo Bad(string _) => new(SignatureStatus.NotSigned, null);
    private static SignatureInfo Good(string _) => new(SignatureStatus.Signed, "Vendor");

    [Fact]
    public void AWindowsNameOutsideWindowsIsALookAlikeAndInsideIsNot()
    {
        Assert.Equal("Msg_LookAlikePath", LookAlike.Check("svchost", @"C:\Users\x\AppData\Roaming\svchost.exe", Good)?.MessageKey);
        Assert.Null(LookAlike.Check("svchost", Path.Combine(System32, "svchost.exe"), Bad)); // never judged by signature
        var defender = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Microsoft", "Windows Defender", "Platform", "4.18.1-0", "MsMpEng.exe");
        Assert.Null(LookAlike.Check("MsMpEng", defender, Bad));
        Assert.Null(LookAlike.Check("svchost", null, Bad)); // unreadable: cannot tell
        // Inside Windows' tree but in a folder any user can write: still a look-alike.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.NotNull(LookAlike.Check("svchost", Path.Combine(windows, "Temp", "svchost.exe"), Good));
        Assert.NotNull(LookAlike.Check("svchost", Path.Combine(System32, "Tasks", "svchost.exe"), Good));
        Assert.NotNull(LookAlike.Check("svchost", Path.Combine(System32, "spool", "drivers", "color", "svchost.exe"), Good));
        Assert.Null(LookAlike.Check("explorer", Path.Combine(windows, "explorer.exe"), Bad));
        Assert.Null(LookAlike.Check("WmiPrvSE", Path.Combine(System32, "wbem", "WmiPrvSE.exe"), Bad));
        Assert.Null(LookAlike.Check("dllhost", Path.Combine(windows, "SysWOW64", "dllhost.exe"), Bad));
    }

    [Fact]
    public void ASecurityNameNeedsAValidSignature()
    {
        Assert.Equal("Msg_LookAlikeSig", LookAlike.Check("ekrn", @"C:\Program Files\ESET\ekrn.exe", Bad)?.MessageKey);
        Assert.Null(LookAlike.Check("ekrn", @"C:\Program Files\ESET\ekrn.exe", _ => new(SignatureStatus.Signed, "ESET, spol. s r.o.")));
        Assert.Null(LookAlike.Check("notepad", @"C:\Temp\notepad.exe", Bad)); // not a protected name
    }

    [Fact]
    public void AFakeSvchostLosesItsProtectionAndCanBeEndedButTheRealOneCannot()
    {
        var fake = Path.Combine(_dir, "svchost.exe");
        File.Copy(Path.Combine(System32, "ping.exe"), fake);
        using var p = Process.Start(new ProcessStartInfo(fake, "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            var entry = new ProcessMonitor().Refresh().Single(e => e.Pid == p.Id);
            Assert.False(entry.IsProtected);
            Assert.Equal("Msg_LookAlikePath", entry.LookAlike?.MessageKey);
            Assert.True(ProcessMonitor.Kill(p.Id, "svchost").Ok);
            Assert.True(p.WaitForExit(5000));

            var real = Process.GetProcessesByName("svchost").First();
            Assert.False(ProcessMonitor.Kill(real.Id, "svchost").Ok); // refused before anything is done
        }
        finally { if (!p.HasExited) p.Kill(); }
    }

    [Fact]
    public void OnlyFilesInAdministratorOnlyFoldersAreRememberedBetweenChecks()
    {
        Assert.True(SignatureCheck.InAdminOnlyFolder(Path.Combine(System32, "cmd.exe")));
        Assert.False(SignatureCheck.InAdminOnlyFolder(Path.Combine(_dir, "x.exe")));
        // A file the user can write is checked again each time: swapping it after a good answer is caught.
        var path = Path.Combine(_dir, "swap.exe");
        File.Copy(SignedExe, path);
        Assert.Equal(SignatureStatus.Signed, SignatureCheck.Verify(path).Status);
        var info = new FileInfo(path); var (len, time) = (info.Length, info.LastWriteTimeUtc);
        var bytes = File.ReadAllBytes(path); bytes[bytes.Length / 3] ^= 0xFF; File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time); // same size, same time
        Assert.Equal(len, new FileInfo(path).Length);
        Assert.Equal(SignatureStatus.Changed, SignatureCheck.Verify(path).Status);
    }

    [Fact]
    public void ASecurityNameMustBeSignedByItsMakerNotJustByAnyone()
    {
        SignatureInfo By(string who) => new(SignatureStatus.Signed, who);
        Assert.Equal("Msg_LookAlikeSig", LookAlike.Check("ekrn", Path.Combine(_dir, "ekrn.exe"), _ => By("Some Corp Ltd"))!.MessageKey);
        Assert.Null(LookAlike.Check("ekrn", Path.Combine(_dir, "ekrn.exe"), _ => By("ESET, spol. s r.o.")));
        Assert.Null(LookAlike.Check("AvastSvc", Path.Combine(_dir, "AvastSvc.exe"), _ => By("Gen Digital Inc."))); // renamed vendor still accepted
        Assert.NotNull(LookAlike.Check("ekrn", @"\\server\share\ekrn.exe", _ => By("ESET")));             // not on this PC's disk
        Assert.Null(LookAlike.Check("ekrn", Path.Combine(_dir, "ekrn.exe"), _ => new(SignatureStatus.Unknown, null))); // unreadable: no accusation
    }

    [Fact]
    public void DefenderIsRecognisedByItsRealFoldersOnly()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(LookAlike.IsDefenderPlace(Path.Combine(profile, "Windows Defender", "MsMpEng.exe")));
        Assert.True(LookAlike.IsDefenderPlace(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Microsoft", "Windows Defender", "Platform", "4.18.1-0", "MsMpEng.exe")));
        Assert.Null(AgentTracer.BlockReason("evil", Path.Combine(profile, "Windows Defender", "evil.exe")));
    }

    [Fact]
    public void ANameOnlyProtectsTheRealFile()
    {
        var unsigned = Path.Combine(_dir, "payload.exe");
        File.WriteAllBytes(unsigned, new byte[] { 0x4D, 0x5A, 1 });
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("WindowsDefender", unsigned));    // named like Defender, runs something else
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("svc", Path.Combine(_dir, "svchost.exe")));
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("BgOptimizer", unsigned));        // named like this app
        Assert.Equal(StartupLock.SecurityTool, StartupSafety.Evaluate("SecurityHealth", Path.Combine(System32, "SecurityHealthSystray.exe")));
        Assert.Null(AgentTracer.BlockReason("svchost", Path.Combine(_dir, "svchost.exe")));     // a fake svchost can be stopped
        Assert.NotNull(AgentTracer.BlockReason("svchost", Path.Combine(System32, "svchost.exe")));
    }

    [Fact]
    public void UserWritableCornersOfWindowsAndDotDotPathsAreNotTrusted()
    {
        Assert.False(SignatureCheck.InAdminOnlyFolder(Path.Combine(System32, "Tasks", "x.exe")));
        Assert.False(SignatureCheck.InAdminOnlyFolder(Path.Combine(System32, "spool", "drivers", "color", "x.exe")));
        Assert.True(SignatureCheck.InAdminOnlyFolder(Path.Combine(System32, "notepad.exe")));
        var platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows Defender", "Platform");
        Assert.False(LookAlike.IsDefenderPlace(platform + @"\..\..\..\..\Users\Public\MsMpEng.exe"));
        Assert.False(SignatureCheck.InAdminOnlyFolder(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\..\Users\Public\x.exe"));
    }

    [Fact]
    public void OnlyTheRealFileIsThisAppOrMicrosoftsSecurityEntry()
    {
        Assert.False(StartupSafety.IsThisAppFile(Path.Combine(_dir, "BgOptimizer.exe")));
        Assert.True(StartupSafety.IsThisAppFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Background Optimizer", "BgOptimizer.exe")));
        // Named like Windows Security but runs a Microsoft-signed program from elsewhere (the test host), or a script host, or a network file.
        var signedCopy = Path.Combine(_dir, "health.exe");
        File.Copy(SignedExe, signedCopy); // Microsoft-signed, but not in Windows' or Defender's folders
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("SecurityHealth", signedCopy));
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("ekrn", Path.Combine(System32, "WindowsPowerShell", "v1.0", "powershell.exe"), startupEntry: true));
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("ekrn", @"\\server\share\ekrn.exe"));
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("ekrn", Path.Combine(System32, "cmd.exe"), startupEntry: true)); // a host, even inside System32
    }

    [Fact]
    public void AnUnresolvedCommandOrAHostIsNeverProtectedByItsName()
    {
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("SecurityHealth", null, commandUnresolved: true));
        Assert.Equal(StartupLock.SecurityTool, StartupSafety.Evaluate("SecurityHealth", null)); // a Store app or task: nothing to resolve

        // Services and processes keep Windows' own hosts protected: the Windows Installer service runs msiexec.
        Assert.Equal(StartupLock.WindowsComponent, StartupSafety.Evaluate("msiexec", Path.Combine(System32, "msiexec.exe")));
        Assert.NotNull(AgentTracer.BlockReason("msiexec", Path.Combine(System32, "msiexec.exe")));
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("Updater", Path.Combine(System32, "rundll32.exe"), startupEntry: true));
    }

    [Fact]
    public void AHugeScriptIsNotReadAndAMultiActionTaskIsNotLockedByItsFirstFile()
    {
        var big = Path.Combine(_dir, "big.cmd");
        using (var f = File.Create(big)) f.SetLength(StartupManager.MaxHashedBytes + 1);
        Assert.StartsWith(StartupManager.TooLargeMarker, StartupManager.ContentHash(big));
        var item = Assert.Single(AgentWatch.Items([new StartupEntry { Name = "B", Command = big, TargetPath = big, Arguments = StartupManager.ContentHash(big), Source = StartupSource.StartupFolderUser }], []));
        Assert.Null(item.Path); // reported as unverifiable, not with a signature
        Assert.Single(AgentWatch.NewSince(new HashSet<string> { item.Key }, [item]));     // reported again although remembered
        Assert.Equal(SignatureStatus.TooLarge, SignatureCheck.Verify(big).Status);         // not read, and not "unreadable"
        Assert.Equal("Msg_LookAlikeSig", LookAlike.Check("ekrn", big, SignatureCheck.Verify)?.MessageKey); // a huge "antivirus" is suspect
        // A security-named entry whose file is gone: no exception, the list still loads.
        var gone = new StartupEntry { Name = "ekrn", Command = Path.Combine(_dir, "gone.exe"), TargetPath = Path.Combine(_dir, "gone.exe"), Source = StartupSource.RegistryRunHkcu };
        StartupManager.Enrich(gone, new Dictionary<string, string?>());
        Assert.Equal(StartupLock.SecurityTool, StartupSafety.Evaluate("ekrn", Path.Combine(_dir, "gone.exe"))); // cannot tell: kept, as before
        Assert.Equal(StartupLock.None, StartupSafety.Evaluate("ekrn", big, startupEntry: true)); // too big to be genuine

        var task = new StartupEntry { Name = "SecurityHealth", Command = @"\\SecurityHealth", TargetPath = Path.Combine(System32, "SecurityHealthSystray.exe"),
            Arguments = "a ; b", ActionCount = 2, Source = StartupSource.ScheduledTask };
        StartupManager.Enrich(task, new Dictionary<string, string?>());
        Assert.Equal(StartupLock.None, task.Lock);
    }
}
