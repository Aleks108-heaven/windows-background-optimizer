using Microsoft.Win32;

namespace BgOptimizer.Services;

/// <summary>
/// Where the view-only switch, the code hash, the wrong-try counter and the "never touch" list are kept: a registry key under
/// HKEY_LOCAL_MACHINE, which by default only an administrator can change. settings.json lives in a folder that
/// any program running as the user can edit, so a lock kept there could be switched off by editing a file; this
/// one cannot be, short of administrator rights (which the lock never claimed to stop). The app runs elevated,
/// so it can write here. Reading never throws; a write reports failure instead of pretending it worked.
/// </summary>
internal sealed class LockStore
{
    public const string DefaultSubKey = @"SOFTWARE\BgOptimizer";

    private const string ViewOnlyValue = "ViewOnly";
    private const string CodeHashValue = "CodeHash";
    private const string FailuresValue = "CodeFailures";
    private const string LockedUntilValue = "CodeLockedUntilUtcTicks";
    // The user's "never touch" names. Kept here because a program running as the user could otherwise add its own
    // name to settings.json (and be left alone) or remove an agent the user protected.
    private const string NeverTouchValue = "NeverTouch";
    // What startup entries, tasks and services existed at the last check, so only new ones are reported (AgentWatch).
    private const string AgentBaselineValue = "AgentBaseline";
    private const int MaxBaseline = 5000;
    private const int MaxFailures = 1000;

    private readonly RegistryHive _hive;
    private readonly string _subKey;

    /// <param name="hive">Tests pass CurrentUser with a throwaway key; the app uses the default.</param>
    public LockStore(RegistryHive hive = RegistryHive.LocalMachine, string subKey = DefaultSubKey)
    {
        _hive = hive;
        _subKey = subKey;
    }

    /// <param name="ViewOnly">Null when never saved (the caller may then import the old settings.json value once).</param>
    /// <param name="CodeHash">Null when no code is set, or when the stored value is unusable.</param>
    /// <param name="NeverTouch">The names, cleaned up; null when never saved (the caller may then import settings.json once).</param>
    public sealed record State(bool? ViewOnly, string? CodeHash, int Failures, DateTime LockedUntilUtc, string? NeverTouch = null)
    {
        public static State Empty { get; } = new(null, null, 0, DateTime.MinValue);
    }

    public State Load()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(_hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(_subKey);
            if (key is null) return State.Empty;

            bool? viewOnly = Read(key, ViewOnlyValue) is int v ? v != 0 : null;
            var hash = Read(key, CodeHashValue) as string;
            if (!ViewOnlyLock.IsValid(hash)) hash = null;
            var failures = Read(key, FailuresValue) is int f ? Math.Clamp(f, 0, MaxFailures) : 0;
            var locked = DateTime.MinValue;
            if (Read(key, LockedUntilValue) is long ticks && ticks > DateTime.MinValue.Ticks && ticks < DateTime.MaxValue.Ticks)
                locked = new DateTime(ticks, DateTimeKind.Utc);
            var neverTouch = Read(key, NeverTouchValue) is string names ? Clean(names) : null;
            return new State(viewOnly, hash, failures, locked, neverTouch);
        }
        catch { return State.Empty; }
    }

    /// <summary>Stores the names, cleaned up the same way as when they are read (an empty list is stored too).</summary>
    public bool SetNeverTouch(string? names) => Write(key => key.SetValue(NeverTouchValue, Clean(names), RegistryValueKind.String));

    private static string Clean(string? names) => string.Join(", ", ProtectedItems.ParseUserNames(names));

    /// <summary>The remembered agent keys; null when never saved.</summary>
    public HashSet<string>? LoadAgentBaseline()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(_hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(_subKey);
            return key is not null && Read(key, AgentBaselineValue) is string[] items
                ? items.Take(MaxBaseline).ToHashSet(StringComparer.Ordinal) : null;
        }
        catch { return null; }
    }

    public bool SetAgentBaseline(IEnumerable<string> keys) =>
        Write(key => key.SetValue(AgentBaselineValue, keys.Distinct().Take(MaxBaseline).ToArray(), RegistryValueKind.MultiString));

    public bool SetViewOnly(bool on) => Write(key => key.SetValue(ViewOnlyValue, on ? 1 : 0, RegistryValueKind.DWord));

    /// <summary>Stores the hash (null removes the code). A new or removed code also starts the wrong-try count afresh.</summary>
    public bool SetCodeHash(string? hash) => Write(key =>
    {
        if (hash is null) key.DeleteValue(CodeHashValue, throwOnMissingValue: false);
        else key.SetValue(CodeHashValue, hash, RegistryValueKind.String);
        key.DeleteValue(FailuresValue, throwOnMissingValue: false);
        key.DeleteValue(LockedUntilValue, throwOnMissingValue: false);
    });

    public bool SetFailures(int failures, DateTime lockedUntilUtc) => Write(key =>
    {
        if (failures <= 0)
        {
            key.DeleteValue(FailuresValue, throwOnMissingValue: false);
            key.DeleteValue(LockedUntilValue, throwOnMissingValue: false);
            return;
        }
        key.SetValue(FailuresValue, Math.Min(failures, MaxFailures), RegistryValueKind.DWord);
        key.SetValue(LockedUntilValue, lockedUntilUtc.ToUniversalTime().Ticks, RegistryValueKind.QWord);
    });

    private bool Write(Action<RegistryKey> change)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(_hive, RegistryView.Registry64);
            using var key = baseKey.CreateSubKey(_subKey, writable: true);
            if (key is null) return false;
            change(key);
            return true;
        }
        catch { return false; }
    }

    private static object? Read(RegistryKey key, string name)
    {
        try { return key.GetValue(name); }
        catch { return null; }
    }
}
