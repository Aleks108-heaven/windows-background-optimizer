using System.IO;
using BgOptimizer.Services;
using Xunit;

namespace BgOptimizer.Tests;

/// <summary>Removing duplicate copies: never the last one, never a changed one, never from a system place.</summary>
[Collection("ViewOnly")]
public class DuplicateCleanerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bgopt-dupclean-" + Guid.NewGuid().ToString("N"));

    public DuplicateCleanerTests()
    {
        ViewOnlyMode.Enabled = false;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        ViewOnlyMode.Enabled = false;
        Directory.Delete(_dir, recursive: true);
    }

    private string Make(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static DuplicateGroup Group(long size, params string[] paths) =>
        new(size, paths.Select(p => new DuplicateFile(p, DateTime.UnixEpoch)).ToList());

    private static DuplicateRemoval Remove(DuplicateGroup group, params string[] chosen) =>
        DuplicateCleaner.Remove(new[] { group }, chosen.ToHashSet(), CancellationToken.None,
            recycle: p => { File.Delete(p); return true; }, allowed: _ => true);

    [Fact]
    public void ARealCopyGoesAndTheOtherStays()
    {
        var a = Make("a.zip", "same"); var b = Make("a - copy.zip", "same");
        var done = Remove(Group(4, a, b), b);
        Assert.Equal(new[] { b }, done.Recycled);
        Assert.Equal(4, done.Bytes);
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(b));
    }

    [Fact]
    public void ChoosingEveryCopyRemovesNone()
    {
        var a = Make("a.zip", "same"); var b = Make("b.zip", "same");
        var done = Remove(Group(4, a, b), a, b);
        Assert.Empty(done.Recycled);
        Assert.All(done.Kept, k => Assert.Equal(KeptReason.LastCopy, k.Reason));
        Assert.True(File.Exists(a) && File.Exists(b));
    }

    [Fact]
    public void AFileThatChangedSinceTheScanStays()
    {
        var a = Make("a.zip", "same"); var b = Make("b.zip", "diff");
        var done = Remove(Group(4, a, b), b);
        Assert.Equal(KeptReason.Changed, Assert.Single(done.Kept).Reason);
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void WhenTheOtherCopyIsGoneThisOneStays()
    {
        var a = Path.Combine(_dir, "gone.zip"); var b = Make("b.zip", "same");
        var done = Remove(Group(4, a, b), b);
        Assert.Empty(done.Recycled);
        Assert.True(File.Exists(b));
    }

    [Fact]
    public void ARefusedMoveIsReportedAndNothingIsClaimed()
    {
        var a = Make("a.zip", "same"); var b = Make("b.zip", "same");
        var done = DuplicateCleaner.Remove(new[] { Group(4, a, b) }, new HashSet<string> { b }, CancellationToken.None,
            recycle: _ => false, allowed: _ => true);
        Assert.Equal(KeptReason.NotRecycled, Assert.Single(done.Kept).Reason);
        Assert.Equal(0, done.Bytes);
    }

    [Fact]
    public void StoppingHalfwayStillReportsWhatWasMoved()
    {
        var a = Make("a.zip", "same"); var b = Make("b.zip", "same"); var c = Make("c.zip", "same");
        using var stop = new CancellationTokenSource();
        var done = DuplicateCleaner.Remove(new[] { Group(4, a, b, c) }, new HashSet<string> { b, c }, stop.Token,
            recycle: p => { File.Delete(p); stop.Cancel(); return true; }, allowed: _ => true);
        Assert.Equal(new[] { b }, done.Recycled);
        Assert.True(File.Exists(c));
    }

    [Fact]
    public void TheFolderCannotBeEmptiedWhileAFileIsBeingMoved()
    {
        var a = Make("a.zip", "same");
        var sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);
        var b = Path.Combine(sub, "b.zip");
        File.WriteAllText(b, "same");

        var done = DuplicateCleaner.Remove(new[] { Group(4, a, b) }, new HashSet<string> { b }, CancellationToken.None,
            recycle: p =>
            {
                // What another program would try: empty the folder so it can be made into a junction.
                File.Delete(p);
                var marker = Assert.Single(Directory.GetFiles(sub));
                Assert.ThrowsAny<IOException>(() => File.Delete(marker));
                Assert.ThrowsAny<IOException>(() => Directory.Delete(sub, recursive: true));
                return true;
            }, allowed: _ => true);

        Assert.Equal(new[] { b }, done.Recycled);
        Assert.Empty(Directory.GetFileSystemEntries(sub)); // the marker goes when the move is over
    }

    [Fact]
    public void ViewOnlyModeRemovesNothing()
    {
        var a = Make("a.zip", "same"); var b = Make("b.zip", "same");
        ViewOnlyMode.Enabled = true;
        Assert.Empty(Remove(Group(4, a, b), b).Recycled);
        Assert.True(File.Exists(b));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\a.zip")]
    [InlineData(@"C:\Program Files\App\a.zip")]
    [InlineData(@"C:\ProgramData\x\a.zip")]
    [InlineData(@"C:\Windows.old\Users\me\a.zip")]
    [InlineData(@"C:\Users\me\AppData\Roaming\a.zip")]
    [InlineData(@"C:\Users\me\.ollama\models\a.zip")]
    [InlineData(@"C:\Users\me\scoop\apps\x\a.zip")]
    [InlineData(@"C:\$Recycle.Bin\S-1\a.zip")]
    [InlineData(@"\\server\share\a.zip")]
    [InlineData(@"C:\Users\me\Videos\..\a.zip")]
    public void SystemProgramAndNetworkPlacesAreRefused(string path) => Assert.False(DuplicateCleaner.IsAllowedPlace(path));

    [Fact]
    public void APersonsOwnFolderOnAFixedDriveIsAllowed()
    {
        var videos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos", "a.mp4");
        Assert.True(DuplicateCleaner.IsAllowedPlace(videos));
    }

    [Fact]
    public void SuggestionKeepsTheShortestPathAndLeavesProgramDataAlone()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var original = Path.Combine(profile, "Documents", "Maps", "a.rar");
        var copy = Path.Combine(profile, "Documents", "Maps - copy", "a.rar");
        var mapOne = Path.Combine(profile, "Documents", "NavA", "France.fbl");
        var mapTwo = Path.Combine(profile, "Documents", "NavB-longer", "France.fbl");

        var extras = DuplicateCleaner.SuggestExtras(new[] { Group(10, copy, original), Group(10, mapOne, mapTwo) });

        Assert.Equal(new[] { copy }, extras);
    }
}

public class DiskUsageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bgopt-disk-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }

    [Fact]
    public void AnInnerAreaIsCountedOnceAndEmptyOnesAreLeftOut()
    {
        var outer = Path.Combine(_dir, "data");
        var inner = Path.Combine(outer, "android");
        Directory.CreateDirectory(inner);
        File.WriteAllBytes(Path.Combine(outer, "a.bin"), new byte[100]);
        File.WriteAllBytes(Path.Combine(inner, "b.bin"), new byte[300]);

        var sizes = DiskUsage.Measure(new[]
        {
            new DiskArea("AppData", outer), new DiskArea("Android", inner), new DiskArea("Videos", Path.Combine(_dir, "none")),
        }, CancellationToken.None);

        Assert.Equal(new[] { "Android", "AppData" }, sizes.Select(s => s.Id));
        Assert.Equal(new long[] { 300, 100 }, sizes.Select(s => s.Bytes));
    }

    [Fact]
    public void EveryAreaHasANameAndAdviceInEveryLanguage()
    {
        foreach (var area in DiskUsage.Areas())
            foreach (var key in new[] { $"Disk_{area.Id}", $"Disk_{area.Id}_d" })
                Assert.NotEqual(key, BgOptimizer.Localization.Loc.Instance[key]);
    }
}

public class ProcessSnapshotTests
{
    [Fact]
    public void ThisProcessIsReportedWithPlausibleNumbers()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var sample = ProcessSnapshot.Read()[me.Id];
        Assert.InRange(sample.PrivateBytes, 1L << 20, me.WorkingSet64 * 2);
        Assert.InRange(sample.CpuTime, TimeSpan.Zero, me.TotalProcessorTime + TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void ProgramTotalsAreTheSumOfTheRowsOfThatName()
    {
        var rows = new ProcessMonitor().Refresh();
        foreach (var program in rows.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            Assert.All(program, r => Assert.Equal(program.Sum(p => p.MemoryBytes), r.ProgramBytes));
    }
}
