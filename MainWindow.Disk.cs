using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using BgOptimizer.Localization;
using BgOptimizer.Models;
using BgOptimizer.Services;

namespace BgOptimizer;

// Checks tab, the disk side: moving duplicate copies to the Recycle Bin, and "where did the space go".
public partial class MainWindow
{
    private readonly ObservableCollection<DiskRow> _diskRows = new();
    private IReadOnlyList<DiskAreaSize> _diskAreas = Array.Empty<DiskAreaSize>();
    private string _diskSummaryKey = "";

    // ---------- Duplicate copies ----------

    private void DuplicateSelectExtras_Click(object sender, RoutedEventArgs e)
    {
        DuplicateGrid.UnselectAll();
        var extras = DuplicateCleaner.SuggestExtras(_duplicateGroups);
        foreach (var row in _duplicateRows)
            if (extras.Contains(row.Path)) DuplicateGrid.SelectedItems.Add(row);
        Log(extras.Count == 0
            ? Loc.Instance["Ck_DupNoSuggestion"]
            : Loc.Instance.Format("Ck_DupSelected", extras.Count, CleanupService.FormatBytes(SizeOf(extras))));
    }

    private long SizeOf(IReadOnlySet<string> paths) =>
        _duplicateGroups.Sum(g => g.Size * g.Files.Count(f => paths.Contains(f.Path)));

    private async void DuplicateRecycle_Click(object sender, RoutedEventArgs e)
    {
        if (ViewOnlyBlocks() || _checkRunning) return;
        var chosen = DuplicateGrid.SelectedItems.OfType<DuplicateRow>().Select(r => r.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (chosen.Count == 0) { Log(Loc.Instance["Msg_NothingSelected"]); return; }

        var items = _duplicateRows.Where(r => chosen.Contains(r.Path)).Select(r => $"{r.Name}  ({r.Size})  —  {r.Folder}").ToList(); // name first: a long path is cut off
        if (!ConfirmDialog.Show(this, Loc.Instance["Dlg_ConfirmTitle"],
                Loc.Instance.Format("Ck_DupRecycleMsg", chosen.Count, CleanupService.FormatBytes(SizeOf(chosen))), items,
                danger: true, Loc.Instance["Ck_DupRecycle"], Loc.Instance["Dlg_Cancel"]))
            return;

        var groups = _duplicateGroups;
        await RunCheckAsync(DuplicateStatusText, async ct =>
        {
            var done = await RunOnShellThread(() => DuplicateCleaner.Remove(groups, chosen, ct));
            foreach (var path in done.Recycled) ActionLog.Write($"Duplicate moved to the Recycle Bin: {path}");
            foreach (var kept in done.Kept) Log(Loc.Instance.Format($"Ck_DupKept_{kept.Reason}", kept.Path));
            Log(Loc.Instance.Format("Ck_DupRecycled", done.Recycled.Count, CleanupService.FormatBytes(done.Bytes)));

            var gone = done.Recycled.ToHashSet(StringComparer.OrdinalIgnoreCase);
            _duplicateGroups = groups
                .Select(g => g with { Files = g.Files.Where(f => !gone.Contains(f.Path)).ToList() })
                .Where(g => g.Files.Count > 1)
                .ToList();
            Fill(_duplicateRows, CheckRows.ForDuplicates(_duplicateGroups));
            return _duplicateSummaryKey = "dup";
        });
    }

    // The shell's file operations expect a single-threaded apartment, which pool threads are not.
    private static Task<T> RunOnShellThread<T>(Func<T> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(work()); }
            catch (OperationCanceledException) { result.SetCanceled(); }
            catch (Exception ex) { result.SetException(ex); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    // ---------- Where the space went ----------

    private async void DiskScan_Click(object sender, RoutedEventArgs e)
    {
        var progress = new Progress<string>(id => DiskStatusText.Text = Loc.Instance.Format("Disk_Measuring", Loc.Instance[$"Disk_{id}"]));
        _diskSummaryKey = "";
        await RunCheckAsync(DiskStatusText, async ct =>
        {
            _diskAreas = await Task.Run(() => DiskUsage.Measure(DiskUsage.Areas(), ct, progress), ct);
            Fill(_diskRows, CheckRows.ForDisk(_diskAreas));
            return _diskSummaryKey = "disk";
        });
    }

    private string DiskSummary()
    {
        if (_diskAreas.Count == 0) return Loc.Instance["Ck_NothingFound"];
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!);
            return Loc.Instance.Format("Disk_Summary", drive.Name,
                CleanupService.FormatBytes(drive.TotalSize - drive.TotalFreeSpace), CleanupService.FormatBytes(drive.TotalSize),
                CleanupService.FormatBytes(_diskAreas.Sum(a => a.Bytes)));
        }
        catch (IOException) { return ""; }
    }

    private void DiskGrid_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        DiskAdviceText.Text = (DiskGrid.SelectedItem as DiskRow)?.Advice ?? "";

    private void DiskOpen_Click(object sender, RoutedEventArgs e) =>
        OpenInExplorer((DiskGrid.SelectedItem as DiskRow)?.Path, openFolderItself: true);

    private void DiskStorageSettings_Click(object sender, RoutedEventArgs e)
    {
        try { ExplorerLauncher.OpenPage("ms-settings:storagesense"); }
        catch (Exception ex) { Log(ex.Message); }
    }
}
