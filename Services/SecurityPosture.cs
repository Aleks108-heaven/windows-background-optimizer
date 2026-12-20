namespace BgOptimizer.Services;

/// <summary>Whether a hardening item is already in place on this PC, still worth doing, or cannot be read.</summary>
public enum PostureState { Done, Open, Unknown }

/// <summary>
/// Reads what this PC already has instead of showing every laptop the same to-do list: WinRM stopped and not starting by
/// itself, inbound SMB blocked, the firewall on for every profile. The Security tab shows ✔ for what is done (with only
/// the button that puts it back) and ▲ for what is open (with the button that does it), and the Overview counts what is
/// open. Pure (the states come in from SecurityManager), so it is tested without changing the machine.
/// </summary>
internal static class SecurityPosture
{
    /// <summary>WinRM is closed when it is not running and will not start by itself (Disabled or Manual).</summary>
    public static PostureState WinRm(string status, string startMode)
    {
        if (string.Equals(status, "Running", StringComparison.OrdinalIgnoreCase)) return PostureState.Open;
        if (string.Equals(startMode, "Auto", StringComparison.OrdinalIgnoreCase)
            || string.Equals(startMode, "Automatic", StringComparison.OrdinalIgnoreCase)) return PostureState.Open;
        if (string.Equals(status, "Stopped", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(startMode, "Disabled", StringComparison.OrdinalIgnoreCase) || string.Equals(startMode, "Manual", StringComparison.OrdinalIgnoreCase)))
            return PostureState.Done;
        return PostureState.Unknown;
    }

    public static PostureState Smb(bool blocked) => blocked ? PostureState.Done : PostureState.Open;

    /// <summary>On for every profile is done; any profile off is open; nothing readable is unknown.</summary>
    public static PostureState Firewall(bool? domain, bool? priv, bool? pub)
    {
        var all = new[] { domain, priv, pub };
        if (all.Any(v => v == false)) return PostureState.Open;
        return all.All(v => v == true) ? PostureState.Done : PostureState.Unknown;
    }

    /// <summary>"✔ Already secured" / "▲ Recommended" / "? Unknown" as a translation key.</summary>
    public static string BadgeKey(PostureState s) => s switch
    {
        PostureState.Done => "Sec_BadgeDone",
        PostureState.Open => "Sec_BadgeOpen",
        _ => "Sec_BadgeUnknown",
    };
}
