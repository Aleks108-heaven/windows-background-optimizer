using System.IO;

namespace BgOptimizer.Services;

/// <summary>Why a startup item cannot be disabled from this app. Turning one back ON is always allowed.</summary>
public enum StartupLock
{
    None,
    SecurityTool,
    WindowsComponent,
    ThisApp,
}

/// <summary>
/// The Startup tab's "locked" rule. Disabling is refused for security software (Windows Security, Defender, and
/// the third-party AV/EDR names the rest of the app already protects), for components that live inside Windows
/// itself, and for this app; all of them are things whose absence the user would not notice until it mattered.
/// Decided from the entry's name and the file it runs, never by running anything.
/// </summary>
internal static class StartupSafety
{
    // Startup-entry names for security software that are not process names in ProtectedItems.
    private static readonly HashSet<string> SecurityEntryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SecurityHealth", "SecurityHealthSystray", "Windows Defender", "WindowsDefender", "WindowsDefenderNotification",
        "MsMpEng", "egui", "ekrn", "AVGUI", "avast", "MBAMService",
    };

    /// <param name="commandUnresolved">True when the entry has a command whose file could not be worked out: then its name
    /// alone protects nothing, since anything could be behind it.</param>
    /// <param name="startupEntry">True for a startup entry or task: one that runs a script or DLL host (cmd, PowerShell,
    /// rundll32...) is not locked, since its name says nothing about what it runs. False for services and processes, where
    /// Windows' own hosts (the Windows Installer service is msiexec) must stay protected.</param>
    public static StartupLock Evaluate(string name, string? targetPath, bool commandUnresolved = false, bool startupEntry = false)
    {
        var exe = string.IsNullOrEmpty(targetPath) ? "" : Path.GetFileNameWithoutExtension(targetPath);
        if (commandUnresolved) return StartupLock.None;
        if (startupEntry && !string.IsNullOrEmpty(targetPath) && AgentWatch.IsHost(targetPath)) return StartupLock.None;

        if (IsThisApp(name, exe, targetPath)) return StartupLock.ThisApp;

        var securityName = SecurityEntryNames.Contains(name) || SecurityEntryNames.Contains(exe)
                           || ProtectedItems.IsSecurityTool(name) || ProtectedItems.IsSecurityTool(exe);
        var windowsName = exe.Length > 0 && ProtectedItems.IsProcessProtected(exe);
        // A name protects only the real thing: an entry named like Defender that runs some other file is not locked.
        if ((securityName || windowsName) && !IsGenuine(name, exe, targetPath)) return StartupLock.None;
        if (securityName) return StartupLock.SecurityTool;
        if (windowsName) return StartupLock.WindowsComponent;
        if (IsInsideWindows(targetPath)) return StartupLock.WindowsComponent;
        return StartupLock.None;
    }

    /// <summary>
    /// The file really is what its name says: in Windows' or Defender's own folders, or validly signed (by the expected
    /// maker for a known security program). A file that cannot be read keeps the protection; unknown is not a verdict.
    /// </summary>
    internal static bool IsGenuine(string name, string exe, string? targetPath)
    {
        if (string.IsNullOrEmpty(targetPath)) return true;                 // nothing to check (a Store app, a task without a file)
        if (!PathProbe.IsOnLocalFixedDrive(targetPath)) return false;      // security software runs from this PC's own disk
        if (AgentWatch.IsHost(targetPath)) return false;                   // PowerShell, cmd, rundll32... run anything: never "the antivirus"
        if (LookAlike.IsInWindowsPlace(targetPath) || LookAlike.IsDefenderPlace(targetPath)) return true;
        if (exe.Length > 0 && ProtectedItems.IsProcessProtected(exe)) return false; // a Windows name outside Windows
        if (MicrosoftEntryNames.Contains(name) || MicrosoftEntryNames.Contains(exe)) return false; // Defender outside Defender's folders
        // A file too big to check is not given the benefit of the doubt: real security software is not 256 MB in one file
        // in a user-writable place.
        if (!SignatureCheck.InAdminOnlyFolder(targetPath) && new FileInfo(targetPath).Length > SignatureCheck.MaxUserFileBytes) return false;
        var sig = SignatureCheck.Verify(targetPath);
        if (!sig.IsValid) return sig.Status == SignatureStatus.Unknown;   // a local file Windows cannot read: keep protecting it
        // The maker the name stands for (the entry's name or its file's), not just anyone with a certificate.
        var makers = LookAlike.ExpectedMakers(exe).Concat(LookAlike.ExpectedMakers(name)).ToArray();
        if (makers.Length == 0) return true;
        var signer = sig.Status == SignatureStatus.Catalog ? "Microsoft" : sig.Signer ?? "";
        return makers.Any(m => signer.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    // Names that only Microsoft's own security components use; real ones live in Windows' or Defender's folders.
    private static readonly HashSet<string> MicrosoftEntryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SecurityHealth", "SecurityHealthSystray", "Windows Defender", "WindowsDefender", "WindowsDefenderNotification", "MsMpEng",
    };

    private static bool IsThisApp(string name, string exe, string? targetPath)
    {
        // When the file is known, it decides: an entry merely named "BgOptimizer" that runs another file is not this app.
        if (!string.IsNullOrEmpty(targetPath)) return IsThisAppFile(targetPath);
        if (exe.Equals("BgOptimizer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("BgOptimizer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Background Optimizer", StringComparison.OrdinalIgnoreCase))
            return true;
        var self = Environment.ProcessPath;
        return !string.IsNullOrEmpty(self) && !string.IsNullOrEmpty(targetPath)
               && string.Equals(self, targetPath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>This very program, or the installed copy in Program Files; not any file that is merely called BgOptimizer.exe.</summary>
    internal static bool IsThisAppFile(string targetPath)
    {
        string full;
        try { full = Path.GetFullPath(targetPath); } catch { return false; }
        var self = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(self) && string.Equals(full, Path.GetFullPath(self), StringComparison.OrdinalIgnoreCase)) return true;
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Background Optimizer", "BgOptimizer.exe");
        return string.Equals(full, installed, StringComparison.OrdinalIgnoreCase);
    }

    // The driver store sits inside Windows but holds vendor helpers (a Realtek audio service, for example);
    // those are ordinary startup items that the user may reasonably switch off.
    internal static bool IsInsideWindows(string? targetPath)
    {
        if (string.IsNullOrEmpty(targetPath)) return false;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!PathProbe.IsUnder(targetPath, windows)) return false;
        return !PathProbe.IsUnder(targetPath, Path.Combine(windows, "System32", "DriverStore"))
               && !PathProbe.IsUnder(targetPath, Path.Combine(windows, "SysWOW64", "DriverStore"));
    }
}
