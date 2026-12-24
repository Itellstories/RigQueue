using System.Globalization;

namespace RigQueue.Core.Queue;

/// <param name="Cpu">Percent of the whole PC.</param>
/// <param name="Memory">Bytes.</param>
public sealed record UsagePoint(DateTime Time, double Cpu, double Memory);

/// <summary>A job's CPU and memory use over its run. Long runs keep fewer readings per minute, so the size stays the same.</summary>
public sealed class UsageTrack
{
    const int MaxPoints = 600;

    readonly List<UsagePoint> _points = [];
    double _step = 1, _peak;
    (DateTime Time, double CpuSeconds)? _last;

    public List<UsagePoint> Points() => [.. _points];

    /// <summary>Starts a new attempt: its CPU time counts from zero again.</summary>
    public void Restart() => (_last, _peak) = (null, 0);

    /// <param name="cpuSeconds">CPU time used since the attempt began.</param>
    public void Add(DateTime time, double cpuSeconds, double memory)
    {
        _peak = Math.Max(_peak, memory); // readings are skipped on long runs, but never a peak
        if (_last is not { } last) { _last = (time, cpuSeconds); return; }
        var passed = (time - last.Time).TotalSeconds;
        if (passed < _step * 0.95) return;
        _last = (time, cpuSeconds);
        _points.Add(new UsagePoint(time, Math.Clamp((cpuSeconds - last.CpuSeconds) / passed / Environment.ProcessorCount * 100, 0, 100), _peak));
        _peak = 0;
        if (_points.Count < MaxPoints) return;
        for (var i = 0; i < MaxPoints / 2; i++)
        {
            UsagePoint a = _points[i * 2], b = _points[i * 2 + 1];
            _points[i] = new UsagePoint(b.Time, (a.Cpu + b.Cpu) / 2, Math.Max(a.Memory, b.Memory));
        }
        _points.RemoveRange(MaxPoints / 2, _points.Count - MaxPoints / 2);
        _step *= 2;
    }

    public void Save(string path)
    {
        if (_points.Count < 2) return;
        try { File.WriteAllLines(path, _points.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Time:O},{p.Cpu:0.##},{p.Memory:0}"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // only the graph is lost
    }

    public static List<UsagePoint> Load(string path)
    {
        var points = new List<UsagePoint>();
        try
        {
            if (File.Exists(path))
                foreach (var line in File.ReadLines(path))
                    if (line.Split(',') is [var time, var cpu, var memory] && DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
                        && double.TryParse(cpu, CultureInfo.InvariantCulture, out var c) && double.TryParse(memory, CultureInfo.InvariantCulture, out var m)) points.Add(new UsagePoint(t, c, m));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return points;
    }
}
