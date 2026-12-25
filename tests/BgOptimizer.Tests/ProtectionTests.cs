using System.IO;
using BgOptimizer.Services;
using Xunit;

namespace BgOptimizer.Tests;

/// <summary>Secure Boot, BitLocker and Defender as the Security tab judges them. Read-only: nothing on the PC is changed.</summary>
public class ProtectionTests
{
    private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0);

    [Fact]
    public void SecureBootAndBitLockerReadTheirWindowsValues()
    {
        Assert.Equal(PostureState.Done, SecurityPosture.SecureBoot(1));
        Assert.Equal(PostureState.Open, SecurityPosture.SecureBoot(0));
        Assert.Equal(PostureState.Unknown, SecurityPosture.SecureBoot(null)); // legacy BIOS start
        Assert.Equal(PostureState.Done, SecurityPosture.BitLocker(1));
        Assert.Equal(PostureState.Open, SecurityPosture.BitLocker(0));
        Assert.Equal(PostureState.Unknown, SecurityPosture.BitLocker(2));
        Assert.Equal(PostureState.Unknown, SecurityPosture.BitLocker(null)); // Home edition or not readable
    }

    [Fact]
    public void DefenderIsFineWhenOnAndRecentOrPassiveBehindAnotherAntivirus()
    {
        Assert.Equal(PostureState.Done, SecurityPosture.Defender(new("Normal", true, true, Now.AddHours(-11)), Now));
        Assert.Equal(PostureState.Done, SecurityPosture.Defender(new("Passive Mode", false, null, Now.AddDays(-90)), Now));
        Assert.Equal(PostureState.Open, SecurityPosture.Defender(new("Normal", false, true, Now), Now));
        Assert.Equal(PostureState.Open, SecurityPosture.Defender(new("Normal", true, true, Now.AddDays(-8)), Now));
        Assert.Equal(PostureState.Done, SecurityPosture.Defender(new("Normal", true, true, Now.AddDays(-7)), Now));
        Assert.Equal(PostureState.Unknown, SecurityPosture.Defender(new(null, null, null, null), Now));
        Assert.Equal(PostureState.Unknown, SecurityPosture.Defender(new("Normal", true, null, null), Now));
    }

    [Fact]
    public void ReadingThisPcNeverThrowsAndFindsDefender()
    {
        var p = ProtectionReader.Read();
        Assert.Matches(@"^[A-Z]:$", p.SystemDrive);
        Assert.NotNull(p.Defender.Mode);
        Assert.NotNull(p.Defender.SignaturesUpdated); // the date really is read, not only the mode
    }
}

/// <summary>The elevated app must never resolve a protocol itself: any program running as the user can redirect one.</summary>
public class ProtocolLaunchTests
{
    [Fact]
    public void NoWindowsPageIsOpenedFromTheElevatedProcess()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains("Tests"))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"ProcessStartInfo\(\s*""[a-z-]+:"))
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void OnlyTheKnownPagesAreHandedToExplorer()
    {
        Assert.False(ExplorerLauncher.OpenPage("ms-settings:startupapps & calc"));
        Assert.False(ExplorerLauncher.OpenPage("http://example.com"));
        Assert.Contains("windowsdefender:", ExplorerLauncher.AllowedPages);
    }
}
