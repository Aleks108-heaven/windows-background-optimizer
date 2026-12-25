using System.Diagnostics;
using System.IO;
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
        Assert.Null(LookAlike.Check("ekrn", @"C:\Program Files\ESET\ekrn.exe", Good));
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
}
