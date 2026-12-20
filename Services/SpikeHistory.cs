namespace BgOptimizer.Services;

/// <summary>One moment the laptop was busy, and the program that was busiest then.</summary>
/// <param name="IsMemory">True for a memory spike (little RAM available), false for a processor spike.</param>
public sealed record Spike(DateTime Time, bool IsMemory, double SystemValue, string Culprit, double CulpritCpu, long CulpritBytes);

/// <summary>
/// "It went red out of nowhere": the answer is usually a program that was busy for a minute and quiet again by the time
/// anyone looked. While the app refreshes, a processor load of at least 70% (or less than 10% of the RAM available) for
/// two refreshes in a row records the time and the busiest program, at most once a minute, the last 20 kept. Shown on the
/// Overview and in the report. Pure (the samples come in), so it is tested without a busy machine.
/// </summary>
internal sealed class SpikeHistory
{
    public const double CpuSpikePercent = 70;
    public const double LowMemoryPercent = 10;
    public const int SamplesInARow = 2;
    public const int Keep = 20;
    public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(1);

    private readonly List<Spike> _items = new();
    private int _cpuStreak, _memStreak;
    private DateTime _lastCpu = DateTime.MinValue, _lastMem = DateTime.MinValue;

    /// <summary>Newest first.</summary>
    public IReadOnlyList<Spike> Items => _items;

    /// <param name="families">Read only when a spike is recorded (grouping every refresh would be wasted work).</param>
    public Spike? Feed(DateTime now, double systemCpu, double availablePercent, Func<IReadOnlyList<ProcessFamily>> families)
    {
        _cpuStreak = systemCpu >= CpuSpikePercent ? _cpuStreak + 1 : 0;
        _memStreak = availablePercent > 0 && availablePercent < LowMemoryPercent ? _memStreak + 1 : 0;

        Spike? recorded = null;
        if (_cpuStreak >= SamplesInARow && now - _lastCpu >= MinGap
            && families().Where(f => f.Name != "Idle").MaxBy(f => f.CpuPercent) is { } busiest)
        {
            _lastCpu = now;
            recorded = Add(new Spike(now, false, systemCpu, busiest.Display, busiest.CpuPercent, busiest.MemoryBytes));
        }
        if (_memStreak >= SamplesInARow && now - _lastMem >= MinGap
            && families().Where(f => f.Name != "Memory Compression").MaxBy(f => f.MemoryBytes) is { } biggest)
        {
            _lastMem = now;
            recorded = Add(new Spike(now, true, availablePercent, biggest.Display, biggest.CpuPercent, biggest.MemoryBytes));
        }
        return recorded;
    }

    private Spike Add(Spike spike)
    {
        _items.Insert(0, spike);
        if (_items.Count > Keep) _items.RemoveAt(_items.Count - 1);
        return spike;
    }
}
