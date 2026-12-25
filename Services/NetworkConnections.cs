using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace BgOptimizer.Services;

/// <summary>One TCP connection or listening port, or one UDP port, and the program that owns it.</summary>
public sealed record NetConnection(string Program, int Pid, string Protocol, string Local, string Remote, string State, string NoteKey)
{
    public string Note => Localization.Loc.Instance[NoteKey];
}

/// <summary>
/// What each program has open on the network right now, read from Windows' own tables (the same ones netstat -ano reads):
/// TCP connections and listening ports, UDP ports, IPv4 and IPv6. Read-only and offline: addresses are shown as numbers,
/// never looked up by name (that would send every address to a DNS server). Blocking stays with the firewall
/// (Security tab, "Block app...").
/// </summary>
internal static class NetworkConnections
{
    public static List<NetConnection> Read()
    {
        var names = new Dictionary<int, string>();
        string Name(int pid)
        {
            if (names.TryGetValue(pid, out var n)) return n;
            try { using var p = Process.GetProcessById(pid); n = p.ProcessName; }
            catch { n = pid == 4 ? "System" : "?"; }
            return names[pid] = n;
        }

        var list = new List<NetConnection>();
        foreach (var (local, remote, state, pid, v6) in Tcp(AF_INET).Concat(Tcp(AF_INET6)))
            list.Add(new(Name(pid), pid, v6 ? "TCP6" : "TCP", local.ToString(), state == 2 ? "" : remote.ToString(), StateName(state), Classify(state, local)));
        foreach (var (local, pid, v6) in Udp(AF_INET).Concat(Udp(AF_INET6)))
            list.Add(new(Name(pid), pid, v6 ? "UDP6" : "UDP", local.ToString(), "", "", Classify(2, local)));

        return list.OrderBy(c => c.NoteKey == "Net_Note_Remote" ? 0 : c.NoteKey == "Net_Note_AllNetworks" ? 1 : 2)
            .ThenBy(c => c.Program, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Protocol).ToList();
    }

    /// <summary>
    /// Connected to another computer; listening on every network (reachable from the local network if the firewall
    /// lets it through); or local only (127.0.0.1, ::1). For the user to read, not a verdict.
    /// </summary>
    internal static string Classify(int tcpState, IPEndPoint local)
    {
        if (tcpState != 2) return IPAddress.IsLoopback(local.Address) ? "Net_Note_Local" : "Net_Note_Remote";
        if (IPAddress.IsLoopback(local.Address)) return "Net_Note_Local";
        return local.Address.Equals(IPAddress.Any) || local.Address.Equals(IPAddress.IPv6Any) ? "Net_Note_AllNetworks" : "Net_Note_OneNetwork";
    }

    internal static string StateName(int state) => state switch
    {
        1 => "CLOSED", 2 => "LISTEN", 3 => "SYN_SENT", 4 => "SYN_RCVD", 5 => "ESTABLISHED", 6 => "FIN_WAIT1", 7 => "FIN_WAIT2",
        8 => "CLOSE_WAIT", 9 => "CLOSING", 10 => "LAST_ACK", 11 => "TIME_WAIT", 12 => "DELETE_TCB", _ => state.ToString(),
    };

    private const int AF_INET = 2, AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_ALL = 5, UDP_TABLE_OWNER_PID = 1;

    private static IEnumerable<(IPEndPoint Local, IPEndPoint Remote, int State, int Pid, bool V6)> Tcp(int family)
    {
        var table = ReadTable(family, (IntPtr buf, ref int size) => GetExtendedTcpTable(buf, ref size, false, family, TCP_TABLE_OWNER_PID_ALL, 0));
        if (table is null) yield break;
        var rowSize = family == AF_INET ? 24 : 56;
        var count = BitConverter.ToInt32(table, 0);
        for (var i = 0; i < count && 4 + (i + 1) * rowSize <= table.Length; i++)
        {
            var o = 4 + i * rowSize;
            if (family == AF_INET)
            {
                var state = BitConverter.ToInt32(table, o);
                yield return (V4(table, o + 4, o + 8), V4(table, o + 12, o + 16), state, BitConverter.ToInt32(table, o + 20), false);
            }
            else
            {
                // ucLocalAddr[16], dwLocalScopeId, dwLocalPort, ucRemoteAddr[16], dwRemoteScopeId, dwRemotePort, dwState, dwOwningPid
                yield return (V6(table, o, o + 20), V6(table, o + 24, o + 44), BitConverter.ToInt32(table, o + 48), BitConverter.ToInt32(table, o + 52), true);
            }
        }
    }

    private static IEnumerable<(IPEndPoint Local, int Pid, bool V6)> Udp(int family)
    {
        var table = ReadTable(family, (IntPtr buf, ref int size) => GetExtendedUdpTable(buf, ref size, false, family, UDP_TABLE_OWNER_PID, 0));
        if (table is null) yield break;
        var rowSize = family == AF_INET ? 12 : 28;
        var count = BitConverter.ToInt32(table, 0);
        for (var i = 0; i < count && 4 + (i + 1) * rowSize <= table.Length; i++)
        {
            var o = 4 + i * rowSize;
            yield return family == AF_INET
                ? (V4(table, o, o + 4), BitConverter.ToInt32(table, o + 8), false)
                : (V6(table, o, o + 20), BitConverter.ToInt32(table, o + 24), true);
        }
    }

    private static IPEndPoint V4(byte[] t, int addr, int port) => new(new IPAddress(BitConverter.ToUInt32(t, addr)), Port(t, port));

    private static IPEndPoint V6(byte[] t, int addr, int port) => new(new IPAddress(t.AsSpan(addr, 16).ToArray()), Port(t, port));

    // The port sits in the low 16 bits in network byte order.
    private static int Port(byte[] t, int o) => (t[o] << 8) | t[o + 1];

    private delegate uint TableCall(IntPtr buffer, ref int size);

    private static byte[]? ReadTable(int family, TableCall call)
    {
        var size = 0;
        call(IntPtr.Zero, ref size);
        for (var attempt = 0; attempt < 4 && size > 0 && size < 64 * 1024 * 1024; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var result = call(buffer, ref size);
                if (result == 0)
                {
                    var bytes = new byte[size];
                    Marshal.Copy(buffer, bytes, 0, size);
                    return bytes;
                }
                if (result != 122) return null; // ERROR_INSUFFICIENT_BUFFER: the table grew, try again with the new size
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return null;
    }

    [DllImport("iphlpapi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
}
