namespace RigQueue.Core.Queue;

/// <summary>
/// Decides which jobs may run side by side while going down the queue once. The scheduler and the forecast both use it.
/// Jobs that say what they use can run next to each other when they use different things. A job that doesn't say could need
/// anything, so it only gets one of the device's ordinary places.
/// </summary>
sealed class Room(IEnumerable<Job> running)
{
    /// <summary>However different they are, more jobs than this at once would only slow each other down.</summary>
    public const int MaxTogether = 4;

    readonly List<Job> _running = [.. running];
    readonly Dictionary<string, Job> _wanted = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _line = [];

    // Another computer has its own GPU and so on. Everything else shares this PC.
    static string Key(Job job, string thing, Func<string, Device?> find) => (find(job.DeviceId) is { Kind: DeviceKind.Ssh } d ? d.Id : "") + "|" + thing;

    public void Add(Job job) => _running.Add(job);

    /// <summary>Null when there is room; otherwise the reason, and then the job keeps its turn ahead of the ones after it.</summary>
    public string? Reason(Job job, Device device, Func<string, Device?> find)
    {
        string? reason = null;
        foreach (var thing in job.Uses)
        {
            var key = Key(job, thing, find);
            if (_running.Find(r => r.Uses.Any(u => Key(r, u, find).Equals(key, StringComparison.OrdinalIgnoreCase))) is { } user) reason = $"Waiting for {thing}, which “{user.Name}” is using";
            else if (_wanted.TryGetValue(key, out var first)) reason = $"Waiting for {thing}, after “{first.Name}”";
            if (reason is not null) break;
        }
        if (reason is null)
        {
            var here = _running.Where(r => r.DeviceId == device.Id).ToList();
            var beside = job.Uses.Length > 0 && !_line.Contains(device.Id) && here.Count < MaxTogether && here.All(r => r.Uses.Length > 0);
            if (here.Count < device.Slots || beside) return null;
            reason = $"Next in line on {device.Name}";
            _line.Add(device.Id);
        }
        foreach (var thing in job.Uses) _wanted.TryAdd(Key(job, thing, find), job);
        return reason;
    }
}
