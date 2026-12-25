using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BgOptimizer.Services;

/// <summary>What Windows says about a file's digital signature.</summary>
public enum SignatureStatus
{
    /// <summary>Not checked, or Windows could not tell (file unreadable, on a network or removable drive).</summary>
    Unknown,
    /// <summary>Signed inside the file, the signature is valid and its certificate chains to a trusted root.</summary>
    Signed,
    /// <summary>Not signed inside, but listed in a signed Windows catalog (how most of Windows' own files are signed).</summary>
    Catalog,
    NotSigned,
    /// <summary>Signed, but the file was changed after signing.</summary>
    Changed,
    /// <summary>Signed with a certificate Windows does not trust (self-made, revoked, distrusted or expired without a timestamp).</summary>
    Untrusted,
    /// <summary>Too big to check in a folder any user can write (over 256 MB): treated as suspicious, not as unreadable.</summary>
    TooLarge,
}

public sealed record SignatureInfo(SignatureStatus Status, string? Signer)
{
    public bool IsValid => Status is SignatureStatus.Signed or SignatureStatus.Catalog;
    public bool IsBad => Status is SignatureStatus.NotSigned or SignatureStatus.Changed or SignatureStatus.Untrusted or SignatureStatus.TooLarge;
}

/// <summary>
/// Checks a program's signature the way Windows does (WinVerifyTrust: the signature in the file, then Windows' signed
/// catalogs), instead of only reading the name a file gives itself, which anyone can write into a file. It is offline:
/// revocation is not checked and nothing is downloaded, so it never waits on the network or reveals what is installed.
/// Only files on this PC's own fixed drives are opened, read-only, and nothing is run. A valid signature says who made
/// the file and that it is unchanged since; it does not prove the program is harmless.
/// </summary>
internal static class SignatureCheck
{
    private static readonly ConcurrentDictionary<(string Path, long Size, DateTime Written), SignatureInfo> Cache = new();

    public static SignatureInfo Verify(string? path)
    {
        if (!PathProbe.IsOnLocalFixedDrive(path)) return new(SignatureStatus.Unknown, null);
        try
        {
            var file = new FileInfo(path!);
            if (!file.Exists) return new(SignatureStatus.Unknown, null);
            // Size and time can be set by whoever can write the file, so a cached answer is only trusted for files in
            // folders that only an administrator (or Windows' installer) can change; anything else is checked every time.
            // A huge file anyone could have put there is not read (Windows would hash all of it): it stays "cannot tell".
            if (!InAdminOnlyFolder(file.FullName))
                return file.Length > MaxUserFileBytes ? new(SignatureStatus.TooLarge, null) : VerifyUncached(file.FullName);
            var key = (file.FullName.ToUpperInvariant(), file.Length, file.LastWriteTimeUtc);
            if (Cache.TryGetValue(key, out var known)) return known;
            var info = VerifyUncached(file.FullName);
            if (Cache.Count > 2000) Cache.Clear();
            Cache[key] = info;
            return info;
        }
        catch { return new(SignatureStatus.Unknown, null); }
    }

    /// <summary>
    /// Program Files (both), and files directly in System32 or SysWOW64. Not System32's subfolders: some of them
    /// (Tasks, spool\drivers\color, ...) can be written by any user.
    /// </summary>
    internal const long MaxUserFileBytes = 256L * 1024 * 1024;

    internal static bool InAdminOnlyFolder(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); } catch { return false; }
        var dir = Path.GetDirectoryName(full)?.TrimEnd('\\') ?? "";
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var wow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64");
        if (string.Equals(dir, system, StringComparison.OrdinalIgnoreCase) || string.Equals(dir, wow, StringComparison.OrdinalIgnoreCase)) return true;
        return new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(Environment.GetFolderPath).Any(folder => folder.Length > 0 && PathProbe.IsUnder(full, folder));
    }

    private static SignatureInfo VerifyUncached(string path)
    {
        var embedded = Classify(VerifyEmbedded(path));
        if (embedded == SignatureStatus.Signed) return new(embedded, PublisherInfo.SignerName(path));
        if (embedded != SignatureStatus.NotSigned) return new(embedded, null);
        return VerifyCatalog(path) ? new(SignatureStatus.Catalog, null) : new(SignatureStatus.NotSigned, null);
    }

    /// <summary>WinVerifyTrust's answer in the words this app uses; anything unexpected is "cannot tell", never "bad".</summary>
    internal static SignatureStatus Classify(int hresult) => unchecked((uint)hresult) switch
    {
        0 => SignatureStatus.Signed,
        0x800B0100 or 0x800B0003 or 0x800B0001 => SignatureStatus.NotSigned, // no signature, unknown file type or provider
        0x80096010 or 0x80096011 => SignatureStatus.Changed,                  // bad digest, the file does not match its signature
        0x800B0109 or 0x800B0111 or 0x800B010C or 0x800B0101 or 0x800B010A or 0x800B0004 or 0x800B0110 or 0x80096019 or 0x80096004
            => SignatureStatus.Untrusted,
        _ => SignatureStatus.Unknown,
    };

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WTD_UI_NONE = 2, WTD_REVOKE_NONE = 0, WTD_CHOICE_FILE = 1, WTD_CHOICE_CATALOG = 2;
    private const uint WTD_STATEACTION_VERIFY = 1, WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_REVOCATION_CHECK_NONE = 0x10, WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000, WTD_DISABLE_MD2_MD4 = 0x2000;

    private static int VerifyEmbedded(string path)
    {
        var pathPtr = Marshal.StringToCoTaskMemUni(path);
        var file = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = pathPtr };
        var filePtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(file, filePtr, false);
            return Run(WTD_CHOICE_FILE, filePtr);
        }
        finally { Marshal.FreeCoTaskMem(filePtr); Marshal.FreeCoTaskMem(pathPtr); }
    }

    private static int Run(uint choice, IntPtr info)
    {
        var data = new WINTRUST_DATA
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
            dwUIChoice = WTD_UI_NONE,
            fdwRevocationChecks = WTD_REVOKE_NONE,
            dwUnionChoice = choice,
            pInfo = info,
            dwStateAction = WTD_STATEACTION_VERIFY,
            dwProvFlags = WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_DISABLE_MD2_MD4,
        };
        var action = GenericVerifyV2;
        var result = WinVerifyTrust(new IntPtr(-1), ref action, ref data); // INVALID_HANDLE_VALUE: no window, no prompt
        data.dwStateAction = WTD_STATEACTION_CLOSE;
        WinVerifyTrust(new IntPtr(-1), ref action, ref data);
        return result;
    }

    /// <summary>True when a signed Windows catalog lists the file's hash and that catalog's signature is valid.</summary>
    private static bool VerifyCatalog(string path)
    {
        foreach (var algorithm in new[] { "SHA256", "SHA1" })
        {
            if (!CryptCATAdminAcquireContext2(out var admin, IntPtr.Zero, algorithm, IntPtr.Zero, 0)) continue;
            try
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                uint size = 0;
                CryptCATAdminCalcHashFromFileHandle2(admin, handle, ref size, null, 0);
                if (size is 0 or > 64) continue;
                var hash = new byte[size];
                if (!CryptCATAdminCalcHashFromFileHandle2(admin, handle, ref size, hash, 0)) continue;

                var catalogInfo = CryptCATAdminEnumCatalogFromHash(admin, hash, size, 0, IntPtr.Zero);
                if (catalogInfo == IntPtr.Zero) continue;
                try
                {
                    var catalog = new CATALOG_INFO { cbStruct = (uint)Marshal.SizeOf<CATALOG_INFO>() };
                    if (!CryptCATCatalogInfoFromContext(catalogInfo, ref catalog, 0)) continue;
                    if (VerifyInCatalog(path, catalog.wszCatalogFile, Convert.ToHexString(hash), admin) == 0) return true;
                }
                finally { CryptCATAdminReleaseCatalogContext(admin, catalogInfo, 0); }
            }
            catch { /* unreadable: not proven to be in a catalog */ }
            finally { CryptCATAdminReleaseContext(admin, 0); }
        }
        return false;
    }

    private static int VerifyInCatalog(string path, string catalogFile, string memberTag, IntPtr admin)
    {
        var catalogPtr = Marshal.StringToCoTaskMemUni(catalogFile);
        var tagPtr = Marshal.StringToCoTaskMemUni(memberTag);
        var memberPtr = Marshal.StringToCoTaskMemUni(path);
        var info = new WINTRUST_CATALOG_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_CATALOG_INFO>(),
            pcwszCatalogFilePath = catalogPtr, pcwszMemberTag = tagPtr, pcwszMemberFilePath = memberPtr, hCatAdmin = admin,
        };
        var infoPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WINTRUST_CATALOG_INFO>());
        try
        {
            Marshal.StructureToPtr(info, infoPtr, false);
            return Run(WTD_CHOICE_CATALOG, infoPtr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(infoPtr); Marshal.FreeCoTaskMem(catalogPtr); Marshal.FreeCoTaskMem(tagPtr); Marshal.FreeCoTaskMem(memberPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO { public uint cbStruct; public IntPtr pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_CATALOG_INFO
    {
        public uint cbStruct; public uint dwCatalogVersion; public IntPtr pcwszCatalogFilePath; public IntPtr pcwszMemberTag;
        public IntPtr pcwszMemberFilePath; public IntPtr hMemberFile; public IntPtr pbCalculatedFileHash; public uint cbCalculatedFileHash;
        public IntPtr pcCatalogContext; public IntPtr hCatAdmin;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct; public IntPtr pPolicyCallbackData; public IntPtr pSIPClientData; public uint dwUIChoice;
        public uint fdwRevocationChecks; public uint dwUnionChoice; public IntPtr pInfo; public uint dwStateAction;
        public IntPtr hWVTStateData; public IntPtr pwszURLReference; public uint dwProvFlags; public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CATALOG_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string wszCatalogFile;
    }

    [DllImport("wintrust.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CryptCATAdminAcquireContext2(out IntPtr admin, IntPtr subsystem, string hashAlgorithm, IntPtr strongHashPolicy, uint flags);

    [DllImport("wintrust.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr admin, SafeFileHandle file, ref uint hashSize, byte[]? hash, uint flags);

    [DllImport("wintrust.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr admin, byte[] hash, uint hashSize, uint flags, IntPtr previous);

    [DllImport("wintrust.dll", SetLastError = true, CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CryptCATCatalogInfoFromContext(IntPtr catalogInfo, ref CATALOG_INFO info, uint flags);

    [DllImport("wintrust.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CryptCATAdminReleaseCatalogContext(IntPtr admin, IntPtr catalogInfo, uint flags);

    [DllImport("wintrust.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CryptCATAdminReleaseContext(IntPtr admin, uint flags);
}

/// <summary>
/// A process that is named like a protected program but is not one: protection by name alone would otherwise shield a
/// fake "svchost" or "MsMpEng". Windows' core processes are recognised by their folder (checking every one of them by
/// signature could fail for a real one and invite the user to end it); security software by a valid signature. A flagged
/// process loses the protection its name gave it, so it can be ended by hand, after confirmation; nothing automatic
/// ever ends anything.
/// </summary>
internal static class LookAlike
{
    public sealed record Finding(string MessageKey, string Detail);

    /// <summary>Process ID to start time of the flagged processes, so a reused ID is never taken for the flagged one.</summary>
    private static readonly ConcurrentDictionary<int, DateTime> Flagged = new();

    /// <summary>Only names that carry protection are worth a check.</summary>
    public static bool Applies(string name) => ProtectedItems.IsProcessProtected(name) || ProtectedItems.IsSecurityTool(name);

    /// <param name="verify">The signature check; passed in so the rule is tested without real files.</param>
    public static Finding? Check(string name, string? imagePath, Func<string, SignatureInfo> verify)
    {
        if (string.IsNullOrEmpty(imagePath) || !CommandPath.IsDrivePath(imagePath)) return null; // unreadable: cannot tell
        if (ProtectedItems.IsProcessProtected(name))
            return IsInWindowsPlace(imagePath) ? null : new("Msg_LookAlikePath", imagePath);
        if (!ProtectedItems.IsSecurityTool(name)) return null;
        // Security software runs from this PC's own disk and is signed by its maker: any valid signature is not enough,
        // because anyone can buy one.
        if (!PathProbe.IsOnLocalFixedDrive(imagePath)) return new("Msg_LookAlikeSig", $"{Loc(SignatureStatus.Unknown)}: {imagePath}");
        var sig = verify(imagePath);
        if (sig.IsBad) return new("Msg_LookAlikeSig", $"{Loc(sig.Status)}: {imagePath}");
        if (sig.Status == SignatureStatus.Unknown) return null; // unreadable file: cannot tell, so no accusation
        var makers = ExpectedMakers(name);
        if (makers.Length == 0) return null;
        var signer = sig.Status == SignatureStatus.Catalog ? "Microsoft" : sig.Signer ?? "";
        return makers.Any(m => signer.Contains(m, StringComparison.OrdinalIgnoreCase))
            ? null
            : new("Msg_LookAlikeSig", $"{signer}: {imagePath}");
    }

    /// <summary>
    /// Who signs each security program, by fragments of the signer's name, generous on purpose: vendors are bought and
    /// renamed (Avast and Norton are now Gen Digital, Carbon Black is Broadcom), and a real antivirus wrongly called a fake
    /// is the worse mistake. A name with no entry is only checked for a valid signature.
    /// </summary>
    internal static string[] ExpectedMakers(string name) => StripExe(name).ToLowerInvariant() switch
    {
        "csfalconservice" or "csfalconcontainer" => ["CrowdStrike"],
        "sentinelagent" or "sentinelservicehost" => ["SentinelOne", "Sentinel Labs"],
        "sophoshealth" or "sophosfilescanner" or "sophossafestore" => ["Sophos"],
        "ekrn" or "ermsg" => ["ESET"],
        "mbam" or "mbamservice" => ["Malwarebytes"],
        "avp" or "avpui" => ["Kaspersky", "AO Kaspersky"],
        "ccsvchst" or "nortonsecurity" or "n360" or "avastsvc" or "avgsvc" => ["Symantec", "NortonLifeLock", "Gen Digital", "Avast", "AVG", "Norton"],
        "mcshield" or "mcafee" or "mfemms" => ["McAfee", "Musarubra", "Trellix"],
        "tmlisten" or "pccntmon" => ["Trend Micro"],
        "cb" or "repmgr" => ["Carbon Black", "VMware", "Broadcom"],
        "cyserver" or "cyveraservice" or "traps" or "pangps" => ["Palo Alto"],
        "cylancesvc" => ["Cylance", "BlackBerry"],
        "wrsa" => ["Webroot", "OpenText", "Carbonite"],
        "bdagent" or "bdredline" or "vsserv" => ["Bitdefender"],
        "fsav" or "fsorsp" => ["F-Secure", "WithSecure"],
        "huntressagent" => ["Huntress"],
        "ciscoamp" => ["Cisco"],
        "qualys-cloud-agent" => ["Qualys"],
        "ir_agent" => ["Rapid7"],
        "taniumclient" => ["Tanium"],
        "veeamagent" => ["Veeam"],
        "acronisagent" => ["Acronis"],
        "sfc" or "msmpengcp" => ["Microsoft"],
        "egui" => ["ESET"],
        "avgui" or "avast" => ["Gen Digital", "Avast", "AVG"],
        _ => [],
    };

    private static string StripExe(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    private static string Loc(SignatureStatus s) => Localization.Loc.Instance[$"Sig_{s}"];

    /// <summary>The admin-only folders Defender is installed in (not any path that merely contains "Windows Defender").</summary>
    internal static bool IsDefenderPlace(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { path = Path.GetFullPath(path); } catch { return false; } // "...\Platform\..\..\Users\x" is not inside

        var data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        return new[]
        {
            Path.Combine(data, "Microsoft", "Windows Defender", "Platform"),
            Path.Combine(pf, "Windows Defender"), Path.Combine(pf, "Windows Defender Advanced Threat Protection"),
            Path.Combine(pf86, "Windows Defender"),
        }.Any(f => PathProbe.IsUnder(path, f));
    }

    /// <summary>Whether a process may be judged by its name: not when it is a flagged look-alike of the same start.</summary>
    public static bool TrustName(int pid, DateTime startTime) => !IsFlagged(pid, startTime);

    /// <summary>
    /// Where Windows keeps its core programs. Only these exact folders, not everything under C:\Windows: several
    /// subfolders there (Temp, Tasks, tracing, spool\drivers\color, ...) can be written by any user, so a fake could sit
    /// inside Windows' own tree. These folders can only be written by Windows' installer.
    /// </summary>
    internal static bool IsInWindowsPlace(string path)
    {
        string? folder;
        try { folder = Path.GetDirectoryName(Path.GetFullPath(path))?.TrimEnd('\\'); }
        catch { return false; }
        if (folder is null) return false;

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var wow = Path.Combine(windows, "SysWOW64");
        string[] exact = { windows, system, wow, Path.Combine(system, "wbem"), Path.Combine(wow, "wbem") };
        if (exact.Any(f => string.Equals(folder, f, StringComparison.OrdinalIgnoreCase))) return true;

        return IsDefenderPlace(path);
    }

    public static void Flag(int pid, DateTime startTime) => Flagged[pid] = startTime;

    public static bool IsFlagged(int pid) => Flagged.ContainsKey(pid);

    public static bool IsFlagged(int pid, DateTime startTime) => Flagged.TryGetValue(pid, out var t) && t == startTime && t != default;

    internal static void ClearForTests() => Flagged.Clear();
}
