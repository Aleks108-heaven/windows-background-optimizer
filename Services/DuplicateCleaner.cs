using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BgOptimizer.Services;

/// <summary>Why a chosen file was left where it is.</summary>
internal enum KeptReason { LastCopy, Place, Changed, NotRecycled }

internal sealed record KeptFile(string Path, KeptReason Reason);

internal sealed record DuplicateRemoval(IReadOnlyList<string> Recycled, long Bytes, IReadOnlyList<KeptFile> Kept);

/// <summary>
/// Moves chosen duplicate copies to the Recycle Bin, never deleting outright, and only when another copy with the same
/// content is proven to stay.
///
/// The app runs as administrator and the folders belong to the user, so for each file: only places where a person keeps
/// their own files are accepted; the file's folder is pinned until the move is over, so it cannot be swapped for a link
/// (see <see cref="Pin"/>), and must really be where the path says; both files are read again just before, and the copy
/// that stays is held open until the other one is gone.
/// </summary>
internal static class DuplicateCleaner
{
    /// <summary>
    /// Kinds of file that are safe to suggest: something a person saved, not a part of a program. Identical map, data or
    /// library files in two program folders are each needed by their own program, so they are never pre-selected.
    /// </summary>
    private static readonly HashSet<string> PersonalTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".webm", ".mp3", ".flac", ".wav", ".m4a", ".jpg", ".jpeg", ".png", ".gif",
        ".heic", ".raw", ".psd", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".zip", ".rar", ".7z", ".iso",
    };

    /// <summary>
    /// In each group with a personal file type, every copy but one. The one kept has the shortest path (the original
    /// rather than "… – copy"), then the oldest date.
    /// </summary>
    public static IReadOnlySet<string> SuggestExtras(IEnumerable<DuplicateGroup> groups)
    {
        var extras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var ordered = group.Files
                .OrderBy(f => f.Path.Length).ThenBy(f => f.ModifiedUtc).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var file in ordered.Skip(1))
                if (PersonalTypes.Contains(Path.GetExtension(file.Path)) && IsAllowedPlace(file.Path))
                    extras.Add(file.Path);
        }
        return extras;
    }

    private static readonly string[] SystemFolders = new[]
    {
        Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
        Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
    }.Select(Environment.GetFolderPath).Where(p => p.Length > 0).ToArray();

    /// <summary>
    /// False for Windows, installed programs, application data, the Recycle Bin, hidden tool folders (".ollama",
    /// ".git") and Scoop's programs, and for drives without a Recycle Bin of their own.
    /// </summary>
    internal static bool IsAllowedPlace(string path)
    {
        if (!SafeAppData.IsPlainLocalPath(path) || path.Length >= 260) return false; // the Recycle Bin call takes no longer path
        foreach (var system in SystemFolders)
            if (path.StartsWith(system.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return false;

        var segments = path.Split('\\');
        for (var i = 1; i < segments.Length - 1; i++)
        {
            var s = segments[i];
            if (s.StartsWith('.') || s.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase)
                || s.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
                || s.Equals("AppData", StringComparison.OrdinalIgnoreCase)
                || s.Equals("scoop", StringComparison.OrdinalIgnoreCase)
                || s.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) return false; // a game's own files
        }

        try { return new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Fixed; }
        catch { return false; }
    }

    /// <param name="chosen">Paths the person picked.</param>
    /// <param name="recycle">Sends one file to the Recycle Bin; tests pass their own.</param>
    /// <param name="allowed">Which places a file may be removed from (<see cref="IsAllowedPlace"/>); tests, which work in the temp folder, pass their own.</param>
    public static DuplicateRemoval Remove(
        IEnumerable<DuplicateGroup> groups, IReadOnlySet<string> chosen, CancellationToken ct,
        Func<string, bool>? recycle = null, Func<string, bool>? allowed = null)
    {
        var recycled = new List<string>();
        var kept = new List<KeptFile>();
        long bytes = 0;

        foreach (var group in groups)
        {
            var victims = group.Files.Where(f => chosen.Contains(f.Path)).Select(f => f.Path).ToList();
            if (victims.Count == 0) continue;
            var stayers = group.Files.Where(f => !chosen.Contains(f.Path)).Select(f => f.Path).ToList();
            if (ViewOnlyMode.Enabled) break;
            if (stayers.Count == 0)
            {
                kept.AddRange(victims.Select(v => new KeptFile(v, KeptReason.LastCopy)));
                continue;
            }

            foreach (var victim in victims)
            {
                // Stopping ends here rather than throwing: what has already been moved must still be reported.
                if (ct.IsCancellationRequested) return new DuplicateRemoval(recycled, bytes, kept);
                KeptReason? reason = null;
                if (!(allowed ?? IsAllowedPlace)(victim))
                    reason = KeptReason.Place;
                else
                {
                    try { reason = RemoveOne(victim, stayers, group.Size, recycle ?? RecycleBin.Send, ct); }
                    catch (OperationCanceledException) { return new DuplicateRemoval(recycled, bytes, kept); }
                }

                if (reason is { } why)
                    kept.Add(new KeptFile(victim, why));
                else
                {
                    recycled.Add(victim);
                    bytes += group.Size;
                }
            }
        }
        return new DuplicateRemoval(recycled, bytes, kept);
    }

    private static KeptReason? RemoveOne(string victim, List<string> stayers, long size, Func<string, bool> recycle, CancellationToken ct)
    {
        try
        {
            using var folder = Pin(Path.GetDirectoryName(victim)!);
            if (folder is null) return KeptReason.Place;

            var file = new FileInfo(victim);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length != size) return KeptReason.Changed;
            var hash = DuplicateFinder.Hash(victim, null, ct);

            foreach (var stayer in stayers)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // No write or delete sharing: the copy that stays cannot change or vanish while the other one goes.
                    using var held = new FileStream(stayer, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (held.Length != size || !SafeAppData.HandlePointsTo(held.SafeFileHandle, stayer)) continue;
                    if (string.Equals(stayer, victim, StringComparison.OrdinalIgnoreCase)) continue;
                    if (DuplicateFinder.Hash(stayer, null, ct) != hash) continue;
                    return recycle(victim) && !File.Exists(victim) ? null : KeptReason.NotRecycled;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return KeptReason.Changed; // no copy left that is still the same: this one may be the only one
        }
        catch (OperationCanceledException) { throw; }
        catch { return KeptReason.Changed; }
    }

    /// <summary>
    /// Keeps <paramref name="folder"/> what and where it is until disposed; null when that cannot be guaranteed.
    /// An open handle stops the folder and everything above it from being renamed, but not from being emptied and then
    /// turned into a junction. A marker file of our own that nothing else may delete keeps it non-empty, and NTFS only
    /// makes a junction out of an empty folder. Both handles are checked after the marker exists.
    /// </summary>
    private static IDisposable? Pin(string folder)
    {
        const uint listDirectory = 0x0001, shareReadWrite = 0x1 | 0x2, openExisting = 3, backupSemantics = 0x02000000;
        var handle = CreateFileW(folder, listDirectory, shareReadWrite, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        FileStream? marker = null;
        try
        {
            if (!handle.IsInvalid && SafeAppData.HandlePointsTo(handle, folder))
            {
                marker = new FileStream(Path.Combine(folder, ".bgopt-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                if (SafeAppData.HandlePointsTo(marker.SafeFileHandle, marker.Name) && SafeAppData.HandlePointsTo(handle, folder))
                    return new Pinned(handle, marker);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        marker?.Dispose();
        handle.Dispose();
        return null;
    }

    private sealed class Pinned(SafeFileHandle folder, FileStream marker) : IDisposable
    {
        public void Dispose()
        {
            marker.Dispose();
            folder.Dispose();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
