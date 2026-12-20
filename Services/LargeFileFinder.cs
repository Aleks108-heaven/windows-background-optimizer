using System.IO;

namespace BgOptimizer.Services;

public sealed record LargeFile(string Path, long Bytes, DateTime ModifiedUtc);

/// <summary>
/// The biggest files, to see where the disk went: by default the whole user profile (Downloads, Documents, videos, and
/// AppData, where model files, VM disks and caches grow), or any folder the user picks. Read-only: it lists, it never
/// deletes; "Open location" shows the file in Explorer so the user decides. Uses the same walk as the duplicate finder:
/// junctions and symbolic links are not entered, cloud-only (OneDrive placeholder) files are skipped because they take
/// no space here, and an unreadable folder skips only that folder.
/// </summary>
internal static class LargeFileFinder
{
    public const long DefaultMinBytes = 100L * 1024 * 1024;
    public const int DefaultMax = 200;

    public static IEnumerable<string> DefaultRoots()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(profile) || !Directory.Exists(profile) ? Array.Empty<string>() : new[] { profile };
    }

    public static IReadOnlyList<LargeFile> Find(IEnumerable<string> roots, long minBytes, int max, CancellationToken ct, IProgress<int>? progress = null)
    {
        var top = new PriorityQueue<LargeFile, long>(); // smallest at the head, so the biggest `max` stay
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var listed = 0;
        foreach (var file in DuplicateFinder.Walk(roots, ct))
        {
            if (++listed % 2000 == 0) progress?.Report(listed);
            long length;
            try
            {
                if (DuplicateFinder.IsCloudOnly(file)) continue;
                length = file.Length;
            }
            catch { continue; }
            if (length < minBytes || !seen.Add(file.FullName)) continue;

            DateTime modified;
            try { modified = file.LastWriteTimeUtc; } catch { modified = default; }
            top.Enqueue(new LargeFile(file.FullName, length, modified), length);
            if (top.Count > max) top.Dequeue();
        }
        progress?.Report(listed);

        var result = new List<LargeFile>(top.Count);
        while (top.Count > 0) result.Add(top.Dequeue());
        result.Reverse(); // biggest first
        return result;
    }
}
