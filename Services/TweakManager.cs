using BgOptimizer.Localization;
using Microsoft.Win32;

namespace BgOptimizer.Services;

/// <summary>
/// A small, curated set of reversible registry tweaks (privacy / background-load). Every value
/// records its Windows default (null = value absent), so switching a tweak off restores the
/// default and Undo restores the exact previous state, including "value did not exist".
/// Deliberately excludes Defender, SmartScreen, UAC, Windows Update and the firewall.
/// </summary>
public class TweakManager
{
    public record RegValue(RegistryHive Hive, string Path, string Name, int Target, int? Default);

    public record Tweak(string Id, bool NeedsAdmin, params RegValue[] Values)
    {
        /// <summary>
        /// Shown and applied only where every key already exists (a vendor's service on that vendor's laptop): writing it
        /// elsewhere would create a key for a service that is not there.
        /// </summary>
        public bool OnlyWhereKeyExists { get; init; }
    }

    /// <summary>A vendor service whose start type is made Manual: it no longer starts at boot, its own app starts it when needed.</summary>
    private static Tweak ServiceOnDemand(string id, string service) =>
        new(id, true, new RegValue(RegistryHive.LocalMachine, $@"SYSTEM\CurrentControlSet\Services\{service}", "Start", 3, 2))
        { OnlyWhereKeyExists = true };

    private const string CV = @"Software\Microsoft\Windows\CurrentVersion";

    private static RegValue User(string path, string name, int target, int? def = null) =>
        new(RegistryHive.CurrentUser, path, name, target, def);

    public static readonly IReadOnlyList<Tweak> Tweaks = new Tweak[]
    {
        new("Telemetry", true,
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0, null)),
        new("AdId", false,
            User($@"{CV}\AdvertisingInfo", "Enabled", 0, 1),
            User($@"{CV}\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0, 1)),
        new("Suggestions", false,
            User($@"{CV}\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "SubscribedContent-338389Enabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "SubscribedContent-353694Enabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "SubscribedContent-353696Enabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "RotatingLockScreenOverlayEnabled", 0, 1)),
        new("BackgroundApps", false,
            User($@"{CV}\BackgroundAccessApplications", "GlobalUserDisabled", 1, 0)),
        new("WebSearch", false,
            User(@"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1, null)),
        new("GameDvr", false,
            User(@"System\GameConfigStore", "GameDVR_Enabled", 0, 1),
            User($@"{CV}\GameDVR", "AppCaptureEnabled", 0, 1)),
        new("StartupDelay", false,
            User($@"{CV}\Explorer\Serialize", "StartupDelayInMSec", 0, null)),

        // Privacy and security, from the same families of settings WinHance groups under Privacy & Security.
        new("Feedback", true,
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", 1, null)),
        new("ErrorReporting", true,
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting", "Disabled", 1, null)),
        new("StartTracking", false,
            User($@"{CV}\Explorer\Advanced", "Start_TrackProgs", 0, 1)),
        new("SuggestedApps", false,
            User($@"{CV}\ContentDeliveryManager", "SilentInstalledAppsEnabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "PreInstalledAppsEnabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "OemPreInstalledAppsEnabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "ContentDeliveryAllowed", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "FeatureManagementEnabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "SoftLandingEnabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "SubscribedContentEnabled", 0, 1)),
        new("SettingsNags", false,
            User($@"{CV}\ContentDeliveryManager", "SubscribedContent-338393Enabled", 0, 1),
            User($@"{CV}\ContentDeliveryManager", "SubscribedContent-310093Enabled", 0, 1),
            User($@"{CV}\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0, 1)),
        new("SearchHistory", false,
            User($@"{CV}\SearchSettings", "IsDeviceSearchHistoryEnabled", 0, 1),
            User($@"{CV}\SearchSettings", "IsDynamicSearchBoxEnabled", 0, 1),
            User($@"{CV}\SearchSettings", "IsMSACloudSearchEnabled", 0, 1),
            User($@"{CV}\SearchSettings", "IsAADCloudSearchEnabled", 0, 1)),
        // Mode 0 is "HTTP only": updates still download from Microsoft, but this PC no longer uploads them to other PCs.
        new("DeliveryOpt", true,
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0, null)),

        // Explorer.
        new("ShowExtensions", false,
            User($@"{CV}\Explorer\Advanced", "HideFileExt", 0, 1)),
        new("QuickAccess", false,
            User($@"{CV}\Explorer", "ShowRecent", 0, 1),
            User($@"{CV}\Explorer", "ShowFrequent", 0, 1),
            User($@"{CV}\Explorer", "ShowCloudFilesInQuickAccess", 0, 1),
            User($@"{CV}\Explorer", "ShowRecommendations", 0, 1)),
        new("SyncAds", false,
            User($@"{CV}\Explorer\Advanced", "ShowSyncProviderNotifications", 0, 1)),

        // Security: stops this PC accepting Windows Remote Assistance invitations (Quick Assist and other tools are separate).
        new("RemoteAssist", true,
            new RegValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Remote Assistance", "fAllowToGetHelp", 0, 1)),

        // 1.6. Privacy: Recall saves screen snapshots on Copilot+ PCs (the Ryzen AI work laptop is one); activity history
        // keeps a timeline of what was opened. Both are documented Windows policies.
        new("Recall", false,
            User(@"Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1, null)),
        new("ActivityHistory", true,
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0, null),
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0, null)),
        // Suggestions: tips and app promotions in Start, and "fun facts" on the lock screen.
        new("StartRecommendations", false,
            User($@"{CV}\Explorer\Advanced", "Start_IrisRecommendations", 0, null)),
        new("LockScreenTips", false,
            User($@"{CV}\ContentDeliveryManager", "SubscribedContent-338387Enabled", 0, 1)),
        // Background: Edge keeps running after its window closes (background mode) and preloads at sign-in (startup boost);
        // Widgets runs its own WebView2 feed. Both are browser/Windows policies, so Edge then says it is "managed".
        new("EdgeBackground", true,
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0, null),
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0, null)),
        // Chrome, like Edge, can keep running after its last window is closed (extensions and web apps in the background).
        new("ChromeBackground", true,
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Google\Chrome", "BackgroundModeEnabled", 0, null)),
        new("Widgets", true,
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0, null)),
        new("Transparency", false,
            User($@"{CV}\Themes\Personalize", "EnableTransparency", 0, 1)),
        // Explorer: open on "This PC" instead of Home; "End task" in a taskbar button's right-click menu, the quickest
        // way to close a frozen app without Task Manager.
        new("LaunchToThisPc", false,
            User($@"{CV}\Explorer\Advanced", "LaunchTo", 1, null)),
        new("TaskbarEndTask", false,
            User($@"{CV}\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask", 1, null)),
        // Security: no AutoRun from any drive (USB sticks, discs); no LLMNR, the old name lookup an attacker on the same
        // Wi-Fi can answer to collect password hashes (local names still resolve through DNS and mDNS).
        new("AutoRun", true,
            new RegValue(RegistryHive.LocalMachine, $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun", 255, null)),
        new("Llmnr", true,
            new RegValue(RegistryHive.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast", 0, null)),

        // Laptop vendors (1.7). ASUS services whose own descriptions say diagnostics, data for diagnostics, software and
        // driver updates, and device migration/backup: none carries a laptop feature (keys, touchpad, screen and fan modes
        // are AsusAppService, ASUSOptimization and AsusPTPService, which are left alone). Manual, not Disabled: MyASUS can
        // still start them when it needs them.
        ServiceOnDemand("AsusAnalysis", "ASUSSystemAnalysis"),
        ServiceOnDemand("AsusDiagnosis", "ASUSSystemDiagnosis"),
        ServiceOnDemand("AsusSoftware", "ASUSSoftwareManager"),
        ServiceOnDemand("AsusSwitchSvc", "ASUSSwitch"),
        // Hardware-accelerated GPU scheduling (Windows Settings > Display > Graphics): the GPU manages its own work queue.
        // Supported by current AMD Radeon and NVIDIA drivers; takes effect after a restart; absent means the driver decides.
        new("Hags", true,
            new RegValue(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2, null))
        { OnlyWhereKeyExists = true },
    };

    /// <summary>False for a tweak that only applies where its keys exist, on a PC where they do not.</summary>
    public static bool IsAvailable(Tweak t) =>
        !t.OnlyWhereKeyExists || t.Values.All(v =>
        {
            try { using var key = Base(v.Hive).OpenSubKey(v.Path); return key is not null; }
            catch { return false; }
        });

    /// <summary>The headings the Tweaks tab shows (Tw_Group_{name}) and which tweak sits under which, in order. Every tweak is in exactly one.</summary>
    public static readonly IReadOnlyList<(string Group, string[] Ids)> Groups = new (string, string[])[]
    {
        ("Privacy", new[] { "Telemetry", "AdId", "Feedback", "ErrorReporting", "StartTracking", "Recall", "ActivityHistory" }),
        ("Suggestions", new[] { "Suggestions", "SuggestedApps", "SettingsNags", "WebSearch", "SearchHistory", "StartRecommendations", "LockScreenTips" }),
        ("Background", new[] { "BackgroundApps", "GameDvr", "StartupDelay", "DeliveryOpt", "EdgeBackground", "ChromeBackground", "Widgets", "Transparency" }),
        ("Explorer", new[] { "ShowExtensions", "QuickAccess", "SyncAds", "LaunchToThisPc", "TaskbarEndTask" }),
        ("Security", new[] { "RemoteAssist", "AutoRun", "Llmnr" }),
        ("Hardware", new[] { "AsusAnalysis", "AsusDiagnosis", "AsusSoftware", "AsusSwitchSvc", "Hags" }),
    };

    public static Tweak Get(string id) => Tweaks.First(t => t.Id == id);

    public bool IsApplied(Tweak t) => t.Values.All(v => Read(v) == v.Target);

    /// <summary>Applies or reverts a tweak; returns the exact prior values so Undo can restore them.</summary>
    public (ActionResult Result, List<(RegValue V, int? Old)> Snapshot) Set(Tweak t, bool enabled)
    {
        var snapshot = new List<(RegValue, int?)>();
        if (ViewOnlyMode.Block(t.Id) is { } viewOnly) return (viewOnly, snapshot);
        if (!IsAvailable(t)) return (new ActionResult(false, "Msg_TweakNotHere", t.Id), snapshot);
        try
        {
            foreach (var v in t.Values)
            {
                snapshot.Add((v, Read(v)));
                Write(v, enabled ? v.Target : v.Default);
            }
            return (new ActionResult(true, enabled ? "Msg_TweakOn" : "Msg_TweakOff", t.Id), snapshot);
        }
        catch (Exception ex)
        {
            Restore(snapshot); // don't leave a half-applied tweak
            return (FailureResult(t.Id, ex), snapshot);
        }
    }

    /// <summary>
    /// "Access denied" although the app runs as administrator means Windows itself guards the value (its UCPD driver
    /// does this for some taskbar and widget settings), so retrying here cannot help: the message says where it can be
    /// changed instead, with a tweak's own advice when it has one.
    /// </summary>
    internal static ActionResult FailureResult(string id, Exception ex)
    {
        if (ex is not UnauthorizedAccessException) return new ActionResult(false, "Msg_SecurityFailed", id, ex.Message);
        var own = $"Msg_TweakBlocked_{id}";
        return new ActionResult(false, Localization.Loc.Instance[own] != own ? own : "Msg_TweakBlocked", id);
    }

    public ActionResult Restore(List<(RegValue V, int? Old)> snapshot)
    {
        if (ViewOnlyMode.Block("tweaks") is { } viewOnly) return viewOnly;
        try
        {
            foreach (var (v, old) in snapshot) Write(v, old);
            return new ActionResult(true, "Msg_TweakOff", "restore");
        }
        catch (Exception ex)
        {
            return new ActionResult(false, "Msg_SecurityFailed", "restore", ex.Message);
        }
    }

    private static RegistryKey Base(RegistryHive hive) =>
        RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);

    private static int? Read(RegValue v)
    {
        try
        {
            using var key = Base(v.Hive).OpenSubKey(v.Path);
            return key?.GetValue(v.Name) is int i ? i : null;
        }
        catch { return null; }
    }

    private static void Write(RegValue v, int? value)
    {
        using var root = Base(v.Hive);
        if (value is int i)
        {
            using var key = root.CreateSubKey(v.Path, writable: true);
            key.SetValue(v.Name, i, RegistryValueKind.DWord);
        }
        else
        {
            using var key = root.OpenSubKey(v.Path, writable: true);
            key?.DeleteValue(v.Name, throwOnMissingValue: false);
        }
    }
}
