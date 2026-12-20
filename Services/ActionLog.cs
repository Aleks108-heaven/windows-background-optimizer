using System.IO;

namespace BgOptimizer.Services;

/// <summary>
/// Append-only record of what the app did (throttle, trim, suspend, resume, memory-pressure changes,
/// start/exit, unhandled errors) in %LocalAppData%\BgOptimizer\actions.log. The on-screen log is capped
/// and lost on exit; this one survives a crash or a hard reset, which is the point: after a freeze it
/// shows whether the app was running and what it had touched. Lines are written through to disk, the file
/// rolls over to actions.log.1 at 1 MB, and writing never throws.
///
/// The app writes here as administrator into a folder the user's programs can change, so every path goes
/// through <see cref="SafeAppData"/>: only a plain local path ending in ".log" is accepted (the optional
/// <c>path</c> argument exists for tests), and the content is written through a handle that was checked to
/// point at that very file.
/// </summary>
internal static class ActionLog
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();

    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BgOptimizer", "actions.log");

    /// <summary>A log path the app will write to: a plain local path (see <see cref="SafeAppData.IsPlainLocalPath"/>) to a .log file.</summary>
    internal static bool IsAcceptablePath(string? path) =>
        SafeAppData.IsPlainLocalPath(path) && string.Equals(Path.GetExtension(path), ".log", StringComparison.OrdinalIgnoreCase);

    public static void Write(string message, string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            if (!IsAcceptablePath(path)) return;
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] {message.ReplaceLineEndings(" ")}{Environment.NewLine}";
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                RollOver(path);
                // WriteThrough: the interesting lines are the last ones before a hang, so don't leave them in the cache.
                SafeAppData.AppendText(path, line, writeThrough: true);
            }
        }
        catch { /* diagnostics must never break the app */ }
    }

    private static void RollOver(string path)
    {
        var backup = path + ".1";
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < MaxBytes) return;
        // Both names are checked: a link planted as actions.log.1 must not receive the old log either.
        if (!SafeAppData.IsSafeToWrite(path) || !SafeAppData.IsSafeToWrite(backup)) return;
        File.Move(path, backup, overwrite: true);
    }
}
