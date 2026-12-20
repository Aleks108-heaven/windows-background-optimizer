using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BgOptimizer.Services;

/// <summary>
/// The app runs as administrator, but its data folder (%LocalAppData%\BgOptimizer) belongs to the user, so any
/// program running as that user can change it, including replacing the folder or a file with a junction or
/// symbolic link that points somewhere only an administrator can write. Writing or deleting through such a link
/// from the elevated app would act on the link's target.
///
/// Three layers, so no single check has to be perfect:
/// 1. <see cref="IsPlainLocalPath"/>: a path is only used when it is a fully qualified local path with no ".."
///    segment, no stream suffix and no device prefix, and normalizing it changes nothing.
/// 2. <see cref="IsSafeToWrite"/>: the folder and the file must not be reparse points (junctions, symlinks).
/// 3. <see cref="OpenVerified"/>: after the file is opened, Windows is asked where the handle really points; if
///    that is not the path the app asked for (a link swapped in between the check and the open), nothing is
///    written and the handle is closed. Content is only ever written through such a verified handle.
/// What is left is the create step itself: a swap timed exactly between the checks and the open can make Windows
/// create an empty file with one of the app's fixed names (actions.log, settings.json, ...) somewhere else. It
/// stays empty, because the verification refuses to write to it.
/// </summary>
internal static class SafeAppData
{
    /// <summary>
    /// True for an ordinary fully qualified local file path ("C:\folder\file.ext"): no relative part, no ".." or "."
    /// segment, no forward slash, no alternate data stream ("file:stream"), no device or long-path prefix ("\\?\",
    /// "\\.\") and no network share. Anything else is refused before any file operation.
    /// </summary>
    public static bool IsPlainLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024) return false;
        if (path.Contains('/') || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        if (!Path.IsPathFullyQualified(path)) return false;
        if (path.IndexOf(':', 2) >= 0) return false; // only the drive letter may have a colon
        if (path.Any(c => char.IsControl(c) || "*?\"<>|".Contains(c))) return false;
        foreach (var segment in path.Split('\\'))
            if (segment is "." or "..") return false;
        try { return string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    public static bool IsSafeToWrite(string filePath)
    {
        try
        {
            if (!IsPlainLocalPath(filePath)) return false;
            var folder = Path.GetDirectoryName(filePath);
            if (string.IsNullOrEmpty(folder)) return false;

            var dir = new DirectoryInfo(folder);
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;

            var file = new FileInfo(filePath);
            return !file.Exists || (file.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Opens the file only if every check passes and the opened handle really is that file; otherwise returns null and
    /// leaves nothing open. <paramref name="deleteOnClose"/> deletes exactly the verified file when the stream closes.
    /// </summary>
    public static FileStream? OpenVerified(string filePath, FileMode mode, FileAccess access, FileShare share, bool writeThrough = false, bool deleteOnClose = false)
    {
        if (!IsSafeToWrite(filePath)) return null;
        var options = (writeThrough ? FileOptions.WriteThrough : FileOptions.None) | (deleteOnClose ? FileOptions.DeleteOnClose : FileOptions.None);
        if (deleteOnClose) share |= FileShare.Delete;
        FileStream? stream = null;
        try
        {
            stream = new FileStream(filePath, mode, access, share, 4096, options);
            if (HandlePointsTo(stream.SafeFileHandle, filePath)) return stream;
        }
        catch { /* refused below */ }
        stream?.Dispose();
        return null;
    }

    /// <summary>Appends UTF-8 text through a verified handle. False when the path is refused or the write fails.</summary>
    public static bool AppendText(string filePath, string text, bool writeThrough = false)
    {
        try
        {
            using var stream = OpenVerified(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, writeThrough);
            if (stream is null) return false;
            stream.Write(Encoding.UTF8.GetBytes(text));
            return true;
        }
        catch { return false; }
    }

    /// <summary>Replaces the whole content through a verified handle (the file is opened first, then truncated).</summary>
    public static bool WriteAllText(string filePath, string text)
    {
        try
        {
            using var stream = OpenVerified(filePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
            if (stream is null) return false;
            stream.SetLength(0);
            stream.Write(Encoding.UTF8.GetBytes(text));
            return true;
        }
        catch { return false; }
    }

    /// <summary>Deletes the file if it exists, through a verified handle, so a link can never redirect the delete.</summary>
    public static bool Delete(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return true;
            using var stream = OpenVerified(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, deleteOnClose: true);
            return stream is not null;
        }
        catch { return false; }
    }

    /// <summary>
    /// Whether an open handle is the file at <paramref name="expectedPath"/>: Windows reports the handle's final path
    /// (after every junction, symlink and mount point), which must equal the expected one once 8.3 short names
    /// ("RUNNER~1") are expanded in both.
    /// </summary>
    internal static bool HandlePointsTo(SafeFileHandle handle, string expectedPath)
    {
        var final = FinalPath(handle);
        if (final is null) return false;
        var expected = LongPath(Path.GetDirectoryName(expectedPath)!) is { } dir
            ? Path.Combine(dir, Path.GetFileName(expectedPath))
            : expectedPath;
        return string.Equals(final, expected, StringComparison.OrdinalIgnoreCase)
               || string.Equals(LongPath(final) ?? final, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0 /* FILE_NAME_NORMALIZED | VOLUME_NAME_DOS */);
        if (length == 0 || length >= buffer.Capacity) return null;
        var path = buffer.ToString();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return null; // a network target is never ours
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static string? LongPath(string path)
    {
        var buffer = new StringBuilder(1024);
        var length = GetLongPathNameW(path, buffer, (uint)buffer.Capacity);
        return length == 0 || length >= buffer.Capacity ? null : buffer.ToString();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);
}
