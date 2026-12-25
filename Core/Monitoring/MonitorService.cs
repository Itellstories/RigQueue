namespace RigQueue.Core.Monitoring;

/// <summary>Samples the PC once a second on its own thread and keeps the recent history for graphs.</summary>
public sealed class MonitorService : IDisposable
{
    public const int HistoryLength = 900; // 15 minutes

    readonly object _lock = new();
    readonly List<SystemSample> _history = new(HistoryLength);
    readonly CancellationTokenSource _stop = new();
    readonly Thread _thread;

    public CpuInfo Cpu { get; private set; } = new("Processor", 0, Environment.ProcessorCount, 0);
    public SystemSample? Latest { get; private set; }
    public IReadOnlyList<ProcessSample> Processes { get; private set; } = [];
    public string? LastError { get; private set; }

    /// <summary>Raised on the sampling thread.</summary>
    public event Action? Sampled;

    public MonitorService()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Monitor", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    void Run()
    {
        using var system = new SystemSampler();
        var processes = new ProcessSampler();
        Cpu = system.Cpu;
        var next = DateTime.UtcNow.AddMilliseconds(500);
        while (!_stop.IsCancellationRequested)
        {
            var wait = next - DateTime.UtcNow;
            if (wait > TimeSpan.Zero && _stop.Token.WaitHandle.WaitOne(wait)) return;
            next = DateTime.UtcNow.AddSeconds(1);
            try
            {
                var sample = system.Sample();
                var list = processes.Sample(system.GpuByProcess);
                sample = sample with { ProgramMemory = list.Aggregate(0UL, (sum, p) => sum + p.Memory) };
                lock (_lock)
                {
                    if (_history.Count >= HistoryLength) _history.RemoveAt(0);
                    _history.Add(sample);
                }
                Latest = sample;
                Processes = list;
                LastError = null;
                Sampled?.Invoke();
            }
            catch (Exception e) { LastError = e.Message; } // one bad reading must not end monitoring
        }
    }

    public List<SystemSample> History(TimeSpan span)
    {
        var from = DateTime.Now - span - TimeSpan.FromSeconds(1.5);
        lock (_lock) return _history.Where(s => s.Time >= from).ToList();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _thread.Join(2000);
    }
}
