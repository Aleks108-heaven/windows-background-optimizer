using System.Diagnostics;
using System.Management;
using System.ServiceProcess;
using BgOptimizer.Localization;
using BgOptimizer.Models;
using Microsoft.Win32;

namespace BgOptimizer.Services;

/// <summary>
/// Reads the services for <see cref="AgentTracer"/> and carries out what the user confirmed. Services are stopped through
/// the service manager and before any process is ended: a service that is asked to stop is not restarted by Windows, one
/// whose process is killed is. Every change goes through SvcManager, StartupManager and ProcessMonitor, so view-only mode
/// and the protected lists apply here exactly as everywhere else. Blocking; call it from a worker thread.
/// </summary>
internal sealed class AgentManager(SvcManager services, StartupManager startup)
{
    /// <summary>What happened, for the log, and how to put it back (null when nothing reversible was changed).</summary>
    /// <param name="Ended">Processes that were ended, for the "came back" watch.</param>
    public sealed record Outcome(IReadOnlyList<ActionResult> Results, Func<ActionResult>? Undo, IReadOnlyList<AgentProcess> Ended);

    /// <summary>Exactly what an action would touch: shown for confirmation, then carried out as shown.</summary>
    public sealed record Plan(IReadOnlyList<AgentService> Stop, IReadOnlyList<(AgentService Service, string Mode)> Modes,
        IReadOnlyList<StartupEntry> Disable, IReadOnlyList<AgentProcess> End)
    {
        public bool IsEmpty => Stop.Count + Modes.Count + Disable.Count + End.Count == 0;
    }

    public static IReadOnlyList<AgentService> ReadServices()
    {
        var list = new List<AgentService>();
        using var searcher = new ManagementObjectSearcher("SELECT Name, DisplayName, ProcessId, PathName, State, StartMode FROM Win32_Service");
        using var results = searcher.Get();
        foreach (var item in results)
        {
            using (item)
            {
                var name = item["Name"]?.ToString() ?? "";
                if (name.Length == 0) continue;
                list.Add(new AgentService(name, item["DisplayName"]?.ToString() ?? name, Convert.ToInt32(item["ProcessId"] ?? 0),
                    CommandPath.ExtractFilePath(item["PathName"]?.ToString()), item["State"]?.ToString() ?? "", item["StartMode"]?.ToString() ?? "",
                    AgentTracer.RestartsAfterFailure(ReadFailureActions(name)), item["PathName"]?.ToString(), ReadServiceDll(name)));
            }
        }
        return list;
    }

    private static string? ReadServiceDll(string service)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}\Parameters", writable: false);
            return key?.GetValue("ServiceDll") is string dll ? Environment.ExpandEnvironmentVariables(dll) : null;
        }
        catch { return null; }
    }

    private static byte[]? ReadFailureActions(string service)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}", writable: false);
            return key?.GetValue("FailureActions") as byte[];
        }
        catch { return null; } // some services keep their key closed; "unknown" is shown as no automatic restart
    }

    /// <param name="keepOff">False: end it now, it may start again later. True: also keep it from starting by itself.</param>
    internal static Plan BuildPlan(AgentTrace trace, bool keepOff)
    {
        var allowed = trace.Services.Where(s => AgentTracer.BlockReason(s) is null).ToList();
        // Processes of a service that must stay are not ended either.
        var keptPids = trace.Services.Except(allowed).Select(s => s.Pid).Where(pid => pid > 0).ToHashSet();
        return new Plan(
            allowed.Where(s => s.IsRunning).ToList(),
            keepOff
                ? allowed.Select(s => (s, Mode: AgentTracer.CalmerStartMode(s))).Where(x => x.Mode is not null).Select(x => (x.s, x.Mode!)).ToList()
                : [],
            keepOff ? trace.Startup.Where(e => e.Enabled && !e.IsReadOnly && e.Lock == StartupLock.None).ToList() : [],
            trace.Family.Where(p => !keptPids.Contains(p.Pid) && AgentTracer.BlockReason(p.Name, p.ImagePath) is null).ToList());
    }

    public Outcome Run(Plan plan)
    {
        var results = new List<ActionResult>();
        var undo = new List<Func<ActionResult>>();
        var ended = new List<AgentProcess>();

        // 1. What would start it again, first; otherwise it could be back before the last step.
        foreach (var (service, mode) in plan.Modes)
        {
            var entry = Entry(service);
            var result = services.SetStartMode(entry, mode);
            results.Add(result);
            if (result.Ok) undo.Add(() => services.SetStartMode(entry, service.StartMode));
        }
        foreach (var entry in plan.Disable)
        {
            var result = startup.SetEnabled(entry, false);
            results.Add(result);
            if (result.Ok) undo.Add(() => startup.SetEnabled(entry, true));
        }

        // 2. The services, asked to stop.
        var stopNames = plan.Stop.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stillRunning = new HashSet<int>();
        foreach (var service in plan.Stop)
        {
            var entry = Entry(service);
            // Stopping a service also stops the ones that depend on it; those were not in the list the user confirmed.
            var result = OtherDependents(service.Name, stopNames) is { Count: > 0 } others
                ? new ActionResult(false, "Msg_AgentDependents", service.DisplayName, string.Join(", ", others))
                : services.Stop(entry);
            results.Add(result);
            if (result.Ok) undo.Add(() => services.Start(entry));
            else stillRunning.Add(service.Pid);
        }

        // 3. The processes that are left. One whose service refused to stop is not killed: Windows would restart it.
        foreach (var process in plan.End)
        {
            if (stillRunning.Contains(process.Pid)) continue;
            if (!IsSameProcess(process)) { ended.Add(process); continue; } // went away together with its service
            var result = ProcessMonitor.Kill(process.Pid, process.Name);
            if (result.Ok) ended.Add(process);
            else if (!IsSameProcess(process)) { ended.Add(process); continue; } // ended by itself in between
            results.Add(result);
        }

        // Put back in the opposite order: a disabled service must get its start type back before it can be started.
        // (Start types were changed first and are restored first; services are started last.)
        return new Outcome(results, undo.Count == 0 ? null : () =>
        {
            var done = undo.Select(u => u()).ToList();
            var failed = done.Where(r => !r.Ok).ToList();
            return failed.Count == 0
                ? new ActionResult(true, "Msg_AgentUndone", done.Count)
                : new ActionResult(false, "Msg_AgentUndoPartly", done.Count - failed.Count, done.Count, failed[0].Message);
        }, ended);
    }

    private static ServiceEntry Entry(AgentService s) => new()
    {
        Name = s.Name, DisplayName = s.DisplayName, Status = s.State, StartType = s.StartMode,
        IsProtected = AgentTracer.BlockReason(s) is not null,
    };

    private static List<string> OtherDependents(string service, HashSet<string> planned)
    {
        try
        {
            using var controller = new ServiceController(service);
            var others = new List<string>();
            foreach (var dependent in controller.DependentServices)
                using (dependent)
                    if (dependent.Status != ServiceControllerStatus.Stopped && !planned.Contains(dependent.ServiceName))
                        others.Add(dependent.DisplayName);
            return others;
        }
        catch { return []; } // cannot be read: the stop itself will report what is wrong
    }

    // Name and start time, so a process ID that Windows has given to another program is never acted on.
    internal static bool IsSameProcess(AgentProcess expected)
    {
        try
        {
            using var live = Process.GetProcessById(expected.Pid);
            if (live.HasExited || !string.Equals(live.ProcessName, expected.Name, StringComparison.OrdinalIgnoreCase)) return false;
            return expected.StartTime == default || live.StartTime == expected.StartTime;
        }
        catch (ArgumentException) { return false; }        // not running
        catch (InvalidOperationException) { return false; } // exited while being read
        catch { return true; }                              // running but unreadable: Kill reports the refusal
    }
}
