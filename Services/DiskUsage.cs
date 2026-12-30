using System.IO;

namespace BgOptimizer.Services;

/// <param name="Id">Also the suffix of the localisation keys Disk_{Id} (name) and Disk_{Id}_d (advice).</param>
internal sealed record DiskArea(string Id, params string[] Paths);

internal sealed record DiskAreaSize(string Id, string Path, long Bytes, int Files, DateTime NewestUtc);

/// <summary>
/// "Where did the space go": the size of the places that usually hold it on a personal PC, with one line of advice each.
/// Read-only. Junctions and symlinks are not followed and cloud-only files count as nothing. A folder that belongs to a
/// more specific line (Android inside AppData, say) is counted there only.
/// </summary>
internal static class DiskUsage
{
    public static IReadOnlyList<DiskArea> Areas()
    {
        static string Of(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var profile = Of(Environment.SpecialFolder.UserProfile);
        var local = Of(Environment.SpecialFolder.LocalApplicationData);
        var system = Path.GetPathRoot(Of(Environment.SpecialFolder.Windows))!;

        return new[]
        {
            new DiskArea("AiModels", Path.Combine(profile, ".ollama"), Path.Combine(profile, ".lmstudio"),
                Path.Combine(profile, ".docker"), Path.Combine(profile, "blobs"), Path.Combine(local, "Docker")),
            new DiskArea("Android", Path.Combine(profile, ".android"), Path.Combine(local, "Android")),
            new DiskArea("Scoop", Path.Combine(profile, "scoop")),
            new DiskArea("OldWindows", Path.Combine(system, "Windows.old")),
            new DiskArea("Videos", Of(Environment.SpecialFolder.MyVideos)),
            new DiskArea("Documents", Of(Environment.SpecialFolder.MyDocuments)),
            new DiskArea("Downloads", Path.Combine(profile, "Downloads")),
            new DiskArea("Pictures", Of(Environment.SpecialFolder.MyPictures), Of(Environment.SpecialFolder.MyMusic)),
            new DiskArea("Desktop", Of(Environment.SpecialFolder.DesktopDirectory)),
            new DiskArea("AppData", Path.Combine(profile, "AppData")),
        };
    }

    /// <summary>Biggest first; areas that do not exist or hold nothing are left out.</summary>
    public static IReadOnlyList<DiskAreaSize> Measure(IReadOnlyList<DiskArea> areas, CancellationToken ct, IProgress<string>? progress = null)
    {
        var claimed = areas.SelectMany(a => a.Paths).Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new List<DiskAreaSize>();

        foreach (var area in areas)
        {
            progress?.Report(area.Id);
            long bytes = 0;
            var files = 0;
            var newest = default(DateTime);
            string? first = null;
            var largest = 0L;

            foreach (var root in area.Paths.Where(p => !string.IsNullOrEmpty(p) && Directory.Exists(p))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                long here = 0;
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    IEnumerable<FileSystemInfo> entries;
                    try { entries = new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos().ToList(); }
                    catch { continue; }

                    foreach (var entry in entries)
                    {
                        try
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (entry is DirectoryInfo dir)
                            {
                                if (!claimed.Contains(dir.FullName, StringComparer.OrdinalIgnoreCase)) pending.Push(dir.FullName);
                                continue;
                            }
                            if (entry is not FileInfo file || DuplicateFinder.IsCloudOnly(file)) continue;
                            here += file.Length;
                            files++;
                            if (file.LastWriteTimeUtc > newest) newest = file.LastWriteTimeUtc;
                        }
                        catch { /* gone or unreadable: not counted */ }
                    }
                }
                bytes += here;
                if (first is null || here > largest) { first = root; largest = here; } // "Open location" goes to the biggest
            }

            if (bytes > 0) result.Add(new DiskAreaSize(area.Id, first!, bytes, files, newest));
        }
        return result.OrderByDescending(a => a.Bytes).ToList();
    }
}
