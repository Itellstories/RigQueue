using System.Text.Json;
using System.Text.Json.Serialization;

namespace RigQueue.Core.Queue;

public sealed record JobSpan(Guid Id, string Name, DateTime Start, DateTime? End, JobState State);

/// <summary>
/// Holds the queue and decides what starts. Jobs run in list order on each device; a job that is still waiting for
/// something never blocks the ones behind it.
/// </summary>
public sealed class QueueEngine : IDisposable
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
    static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

    readonly object _lock = new();
    readonly RigState _state;
    readonly Dictionary<Guid, JobRun> _runs = [];
    readonly Dictionary<string, DateTime> _lastStart = [];
    readonly Dictionary<Guid, string> _stoppedBy = [];
    readonly Dictionary<Guid, UsageTrack> _usage = [];
    readonly List<Job> _ended = [];
    (DateTime At, Dictionary<Guid, DateTime> Starts)? _forecast;
    readonly string _file, _logs, _scripts;
    readonly Tools _tools;
    readonly Func<Device, DeviceStatus> _status;
    readonly Func<Device, Load?> _load;
    readonly Timer _timer;
    bool _closing;

    /// <summary>Raised on a background thread after anything about the queue changes.</summary>
    public event Action? Changed;
    public event Action<Job>? JobFinished;

    public string? StartupWarning { get; }
    public string LogDir => _logs;

    public QueueEngine(string dataDir, Tools tools, Func<Device, DeviceStatus> status, Func<Device, Load?> load)
    {
        (_tools, _status, _load) = (tools, status, load);
        Directory.CreateDirectory(dataDir);
        _file = Path.Combine(dataDir, "queue.json");
        _logs = Path.Combine(dataDir, "logs");
        _scripts = Path.Combine(dataDir, "scripts");
        Directory.CreateDirectory(_logs);

        _state = new RigState();
        if (File.Exists(_file))
        {
            try { _state = JsonSerializer.Deserialize<RigState>(File.ReadAllText(_file), Json) ?? new RigState(); }
            catch (Exception e) when (e is JsonException or NotSupportedException)
            {
                var backup = $"{_file}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
                File.Move(_file, backup);
                StartupWarning = $"The saved queue couldn't be read, so RigQueue started with an empty one. The old file is kept at {backup}.";
            }
        }
        if (_state.Devices.All(d => d.Id != Device.ThisPcId))
            _state.Devices.Insert(0, new Device { Id = Device.ThisPcId, Name = "This PC", Kind = DeviceKind.ThisPc });
        foreach (var job in _state.Jobs.Where(j => j.IsActive).ToList())
        {
            job.State = JobState.Interrupted;
            job.Message = "RigQueue closed while this was running.";
            job.Finished = File.GetLastWriteTime(_file);
            PlanNext(job);
        }
        _timer = new Timer(_ => Tick(), null, 300, 500);
    }

    // ---- reading ----

    public bool QueuePaused { get { lock (_lock) return _state.QueuePaused; } }
    public List<Job> Jobs() { lock (_lock) return _state.Jobs.Select(j => j.Clone()).ToList(); }
    public List<Device> Devices() { lock (_lock) return _state.Devices.Select(d => d.Clone()).ToList(); }
    public string LogPath(Guid id) => Path.Combine(_logs, id.ToString("N") + ".log");
    public int RunningCount { get { lock (_lock) return _runs.Count; } }

    /// <summary>Whether a job is running, or one will start by itself without anyone doing something and without a set time.</summary>
    public bool HasMoreToDo()
    {
        lock (_lock)
            return _runs.Count > 0 || !_state.QueuePaused && _state.Jobs.Any(j => j is { State: JobState.Queued, OnHold: false, NeedsApproval: false } && !(j.NotBefore > DateTime.Now)
                && !GroupPaused(j.Group) && FindDevice(j.DeviceId) is { Paused: false } d && _status(d).Online && (j.AfterJobId is not { } after || Find(after) is not { State: JobState.Queued or JobState.Interrupted }));
    }

    public List<JobSpan> Spans()
    {
        lock (_lock) return _state.Jobs.Where(j => j.Started is not null).Select(j => new JobSpan(j.Id, j.Name, j.Started!.Value, j.IsActive ? null : j.Finished, j.State)).ToList();
    }

    /// <summary>Which job each local process belongs to.</summary>
    public Dictionary<int, string> JobByProcess()
    {
        var map = new Dictionary<int, string>();
        lock (_lock)
            foreach (var (id, run) in _runs)
                if (Find(id) is { } job)
                    foreach (var pid in run.Pids()) map[pid] = job.Name;
        return map;
    }

    public JobUsage LiveUsage(Guid id) { lock (_lock) return _runs.TryGetValue(id, out var run) ? run.Usage() : default; }

    /// <summary>How long this command took on this device the last time it succeeded.</summary>
    public TimeSpan? Estimate(Job job) { lock (_lock) return _state.Durations.TryGetValue(DurationKey(job), out var s) ? TimeSpan.FromSeconds(s) : null; }

    /// <summary>CPU and memory over the job's run. Empty when it ran on another device or ended within seconds.</summary>
    public List<UsagePoint> Usage(Guid id)
    {
        lock (_lock) if (_usage.TryGetValue(id, out var track)) return track.Points();
        return UsageTrack.Load(UsagePath(id));
    }

    string UsagePath(Guid id) => Path.Combine(_logs, id.ToString("N") + ".usage");

    static string DurationKey(Job job) => $"{job.DeviceId}|{job.WorkingDir}|{job.Command}";
    Job? Find(Guid id) => _state.Jobs.Find(j => j.Id == id);
    Device? FindDevice(string id) => _state.Devices.Find(d => d.Id == id);

    // ---- changing the queue ----

    public void Add(IEnumerable<Job> jobs) => Change(() => _state.Jobs.AddRange(jobs.Select(j => Settle(j.Clone()))));

    /// <summary>Gives a repeating job its first start time and an identity for the series.</summary>
    static Job Settle(Job job)
    {
        if (RepeatRule.Parse(job.Repeat) is not { } rule) (job.Repeat, job.Series) = ("", null);
        else (job.Series, job.NotBefore) = (job.Series ?? Guid.NewGuid(), job.NotBefore ?? rule.First(DateTime.Now));
        return job;
    }

    /// <summary>Replaces a waiting or finished job's settings. Returns what is wrong, or null.</summary>
    public string? Update(Job edited)
    {
        string? problem = null;
        Change(() =>
        {
            var index = _state.Jobs.FindIndex(j => j.Id == edited.Id);
            if (index < 0) problem = "This job is no longer in the queue.";
            else if (_state.Jobs[index].State != JobState.Queued) problem = "This job has already started, so it can't be edited.";
            else if (DependsOn(edited.AfterJobId, edited.Id)) problem = "These jobs would wait for each other forever. Pick a different job to run after.";
            else
            {
                var job = Settle(edited.Clone());
                (job.AddedBy, job.NeedsApproval) = (_state.Jobs[index].AddedBy, _state.Jobs[index].NeedsApproval);
                _state.Jobs[index] = job;
            }
        });
        return problem;
    }

    bool DependsOn(Guid? from, Guid target)
    {
        for (var steps = 0; from is { } id && steps <= _state.Jobs.Count; steps++)
        {
            if (id == target) return true;
            from = Find(id)?.AfterJobId;
        }
        return false;
    }

    public void SetQueuePaused(bool paused) => Change(() => _state.QueuePaused = paused);

    public List<string> PausedGroups() { lock (_lock) return [.. _state.PausedGroups]; }
    bool GroupPaused(string group) => group.Length > 0 && _state.PausedGroups.Contains(group, StringComparer.OrdinalIgnoreCase);

    /// <summary>Like pausing the queue, for one group: running jobs keep going and no new ones start.</summary>
    public void SetGroupPaused(string group, bool paused) => Change(() =>
    {
        _state.PausedGroups.RemoveAll(g => g.Equals(group, StringComparison.OrdinalIgnoreCase));
        if (paused) _state.PausedGroups.Add(group);
    });

    public Preferences Preferences { get { lock (_lock) return _state.Preferences.Clone(); } }
    public void EditPreferences(Action<Preferences> edit) => Change(() => edit(_state.Preferences));

    public void SetHold(Guid id, bool hold) => Change(() => { if (Find(id) is { State: JobState.Queued } j) j.OnHold = hold; });

    /// <summary>Moves a waiting job past the nearest waiting job in that direction, or all of them.</summary>
    public void Move(Guid id, int direction, bool toEnd = false) => Change(() =>
    {
        while (true)
        {
            var from = _state.Jobs.FindIndex(j => j.Id == id);
            if (from < 0 || _state.Jobs[from].State != JobState.Queued) return;
            var to = from + direction;
            while (to >= 0 && to < _state.Jobs.Count && _state.Jobs[to].State != JobState.Queued) to += direction;
            if (to < 0 || to >= _state.Jobs.Count) return;
            var job = _state.Jobs[from];
            _state.Jobs.RemoveAt(from);
            _state.Jobs.Insert(to, job);
            if (!toEnd) return;
        }
    });

    /// <param name="by">The program that asked for it; null when it was done in the window.</param>
    public void Cancel(Guid id, string? by = null)
    {
        Change(() =>
        {
            if (_runs.TryGetValue(id, out var run))
            {
                if (by is not null) _stoppedBy.TryAdd(id, by);
                run.Cancel();
            }
            else if (Find(id) is { State: JobState.Queued } job)
            {
                job.State = JobState.Cancelled;
                job.Finished = DateTime.Now;
                job.Message = $"{by ?? "You"} cancelled it before it started." + (job.Repeat.Length > 0 ? " It won't repeat any more." : "");
            }
        });
    }

    /// <summary>Freezes or continues a running job. Returns false when the device can't do that. May take a moment for remote jobs.</summary>
    public bool SetJobPaused(Guid id, bool pause)
    {
        JobRun? run;
        lock (_lock) _runs.TryGetValue(id, out run);
        if (run is null || !run.SetPaused(pause)) return false;
        Change(() => { if (Find(id) is { IsActive: true } job) job.State = pause ? JobState.Paused : JobState.Running; });
        return true;
    }

    /// <summary>Puts a finished job back at the end of the queue with a clean slate.</summary>
    public void RunAgain(Guid id, bool needsApproval = false) => Change(() =>
    {
        if (Find(id) is not { IsFinished: true } job) return;
        _state.Jobs.Remove(job);
        _state.Jobs.Add(job);
        // If the series is still going, this is one extra run and not a second series.
        if (_state.Jobs.Any(j => j.Id != id && !j.IsFinished && j.Series is { } s && s == job.Series)) (job.Repeat, job.Series) = ("", null);
        (job.State, job.Attempt, job.Started, job.Finished, job.RetryAt, job.ExitCode, job.Message) = (JobState.Queued, 0, null, null, null, null, "");
        (job.CpuSeconds, job.PeakUsed, job.PeakReserved, job.NotBefore, job.OnHold, job.NeedsApproval) = (0, 0, 0, null, false, needsApproval);
        TryDelete(LogPath(id));
        TryDelete(UsagePath(id));
    });

    /// <summary>Ignores the start conditions and starts now, even if the queue is paused or the device is full.</summary>
    public string? StartNow(Guid id)
    {
        string? problem = null;
        Change(() =>
        {
            if (Find(id) is not { State: JobState.Queued } job) return;
            var device = FindDevice(job.DeviceId);
            if (job.NeedsApproval) problem = $"Approve “{job.Name}” before starting it.";
            else if (device is null) problem = "Its device was removed.";
            else if (_status(device) is { Online: false } s) problem = $"{device.Name}: {s.Message}";
            else Start(job, device);
        });
        return problem;
    }

    public void Remove(IEnumerable<Guid> ids)
    {
        var set = ids.ToHashSet();
        Change(() => RemoveWhere(j => set.Contains(j.Id) && !j.IsActive));
    }

    public void ClearFinished() => Change(() => RemoveWhere(j => j.IsFinished));

    void RemoveWhere(Func<Job, bool> match)
    {
        var gone = _state.Jobs.Where(match).ToList();
        foreach (var job in gone)
        {
            foreach (var waiting in _state.Jobs.Where(j => j.AfterJobId == job.Id && j.State == JobState.Queued))
            {
                waiting.AfterJobId = null;
                // Don't let a job slip through just because the one it depended on was deleted.
                if (job.State != JobState.Succeeded && !gone.Contains(waiting)) waiting.OnHold = true;
            }
            _state.Jobs.Remove(job);
            TryDelete(LogPath(job.Id));
            TryDelete(UsagePath(job.Id));
            TryDelete(Path.Combine(_scripts, job.Id.ToString("N") + ".cmd"));
        }
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ---- programs outside the window ----

    public void Approve(IEnumerable<Guid> ids) => Change(() => { foreach (var id in ids) if (Find(id) is { State: JobState.Queued } job) job.NeedsApproval = false; });

    public void Decline(IEnumerable<Guid> ids) => Change(() =>
    {
        foreach (var id in ids)
            if (Find(id) is { State: JobState.Queued, NeedsApproval: true } job)
                (job.State, job.Finished, job.Message) = (JobState.Cancelled, DateTime.Now, "You declined it.");
    });

    public bool OutsideAccess
    {
        get { lock (_lock) return _state.OutsideAccess; }
        set => Change(() => _state.OutsideAccess = value);
    }

    public bool ApproveFirst
    {
        get { lock (_lock) return _state.ApproveFirst; }
        set => Change(() => _state.ApproveFirst = value);
    }

    public List<OutsideApp> OutsideApps() { lock (_lock) return _state.OutsideApps.Select(a => a.Clone()).ToList(); }
    OutsideApp? FindApp(string name) => _state.OutsideApps.Find(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    public void ForgetApp(string app) => Change(() => _state.OutsideApps.RemoveAll(a => a.Name.Equals(app, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Remembers a program so it shows up in the list of apps.</summary>
    public void SawApp(string name)
    {
        lock (_lock) if (FindApp(name) is { } known && DateTime.Now - known.LastSeen < TimeSpan.FromMinutes(1)) return;
        Change(() =>
        {
            if (FindApp(name) is { } known) { known.LastSeen = DateTime.Now; return; }
            _state.OutsideApps.Add(new OutsideApp { Name = name, LastSeen = DateTime.Now });
            // Programs pick their own names, so don't let one fill the list.
            if (_state.OutsideApps.Count > 30 && _state.OutsideApps.MinBy(a => a.LastSeen) is { } oldest) _state.OutsideApps.Remove(oldest);
        });
    }

    // ---- devices ----

    public void SaveDevice(Device device) => Change(() =>
    {
        var index = _state.Devices.FindIndex(d => d.Id == device.Id);
        if (index < 0) _state.Devices.Add(device.Clone());
        else _state.Devices[index] = device.Clone();
    });

    public void EditDevice(string id, Action<Device> edit) => Change(() => { if (FindDevice(id) is { } d) edit(d); });

    public string? RemoveDevice(string id)
    {
        string? problem = null;
        Change(() =>
        {
            if (id == Device.ThisPcId) problem = "This PC can't be removed.";
            else if (_state.Jobs.Any(j => j.DeviceId == id && !j.IsFinished)) problem = "Jobs are still waiting or running on this device. Finish, move or remove them first.";
            else _state.Devices.RemoveAll(d => d.Id == id);
        });
        return problem;
    }

    // ---- scheduling ----

    void Change(Action action)
    {
        lock (_lock)
        {
            action();
            Schedule(out _);
            Save();
        }
        Announce();
    }

    /// <summary>Tells the window about changes, and about jobs that ended. Call it without holding the lock.</summary>
    void Announce()
    {
        List<Job> ended;
        lock (_lock)
        {
            _forecast = null;
            ended = [.. _ended];
            _ended.Clear();
        }
        Changed?.Invoke();
        foreach (var job in ended) JobFinished?.Invoke(job);
    }

    /// <summary>Everything that happens once a job has its final result.</summary>
    void End(Job job)
    {
        _ended.Add(job.Clone());
        PlanNext(job);
    }

    /// <summary>Queues the next run of a repeating job. Earlier runs stay in the list, the last ten of them.</summary>
    void PlanNext(Job job)
    {
        const int keep = 10;
        if (RepeatRule.Parse(job.Repeat) is not { } rule) return;
        var next = job.Clone();
        (next.Id, next.State, next.Attempt, next.Created) = (Guid.NewGuid(), JobState.Queued, 0, DateTime.Now);
        (next.Started, next.Finished, next.RetryAt, next.ExitCode, next.Message, next.WaitingFor) = (null, null, null, null, "", "");
        (next.CpuSeconds, next.PeakUsed, next.PeakReserved, next.OnHold, next.AfterJobId) = (0, 0, 0, false, null);
        next.NotBefore = rule.Next(job.Started ?? DateTime.Now, DateTime.Now);
        _state.Jobs.Add(next);
        var old = _state.Jobs.Where(j => j.IsFinished && j.Series == job.Series).OrderByDescending(j => j.Finished).Skip(keep).Select(j => j.Id).ToHashSet();
        if (old.Count > 0) RemoveWhere(j => old.Contains(j.Id));
    }

    void Tick()
    {
        bool changed;
        lock (_lock)
        {
            if (_closing) return;
            changed = Schedule(out var save);
            if (save) Save();
            foreach (var (id, run) in _runs)
                if (run.Now() is { } now && _usage.TryGetValue(id, out var track)) track.Add(DateTime.Now, now.CpuSeconds, now.Memory, now.Reserved);
        }
        if (changed) Announce();
    }

    /// <param name="save">Something worth keeping changed, not just the text that says what a job is waiting for.</param>
    bool Schedule(out bool save)
    {
        save = false;
        if (_closing) return false;
        var changed = false;
        var room = new Room(_state.Jobs.Where(j => _runs.ContainsKey(j.Id)));
        foreach (var job in _state.Jobs.Where(j => j.State == JobState.Queued).ToList())
        {
            var reason = WaitReason(job, room, out var device);
            if (job.State != JobState.Queued) { changed = save = true; continue; } // skipped
            if (reason is null) { Start(job, device!); if (job.IsActive) room.Add(job); changed = save = true; }
            else if (job.WaitingFor != reason) { job.WaitingFor = reason; changed = true; }
        }
        return changed;
    }

    /// <summary>Null when the job may start now; otherwise the reason it can't, in words for the queue list.</summary>
    string? WaitReason(Job job, Room room, out Device? device)
    {
        device = FindDevice(job.DeviceId);
        if (device is null) return "Its device was removed";
        if (job.AfterJobId is { } after && Find(after) is { State: not JobState.Succeeded } first)
        {
            if (first.State is JobState.Failed or JobState.TimedOut or JobState.Cancelled or JobState.Skipped)
            {
                job.State = JobState.Skipped;
                job.Finished = DateTime.Now;
                job.Message = $"Skipped because “{first.Name}” didn't succeed.";
                End(job);
                return "";
            }
            return first.State == JobState.Interrupted ? $"Waiting for “{first.Name}”, which was interrupted" : $"After “{first.Name}”";
        }
        if (job.NeedsApproval) return "Waiting for your approval";
        if (job.OnHold) return "On hold";
        if (_state.QueuePaused) return "Queue is paused";
        if (GroupPaused(job.Group)) return $"{job.Group} is paused";
        if (device.Paused) return $"{device.Name} is paused";
        var now = DateTime.Now;
        if (job.RetryAt is { } retry && retry > now) return $"Trying again at {retry:T}";
        if (job.NotBefore is { } at && at > now) return at.Date == now.Date ? $"Starts at {at:t}" : $"Starts {at:ddd d MMM, HH:mm}";
        var status = _status(device);
        if (!status.Online) return status.Message.Length > 0 ? status.Message : $"{device.Name} is not connected";
        return room.Reason(job, device, FindDevice) ?? LoadReason(job, device);
    }

    /// <summary>
    /// Plays the queue forward to see when waiting jobs should start, going by how long each command took last time. Leaves
    /// out jobs it can't know about: those behind a command that hasn't run before, on hold, or waiting for the PC to calm down.
    /// </summary>
    public Dictionary<Guid, DateTime> StartTimes()
    {
        lock (_lock)
        {
            if (_forecast is not { } known || DateTime.Now - known.At > TimeSpan.FromSeconds(5)) _forecast = known = (DateTime.Now, Forecast(DateTime.Now));
            return new(known.Starts);
        }
    }

    Dictionary<Guid, DateTime> Forecast(DateTime now)
    {
        var starts = new Dictionary<Guid, DateTime>();
        if (_state.QueuePaused) return starts;
        TimeSpan? Usual(Job j) => _state.Durations.TryGetValue(DurationKey(j), out var s) ? TimeSpan.FromSeconds(s) : null;

        // The end is null when nobody knows: a first run, one that is paused, or one that takes longer than usual.
        var running = new List<(Job Job, DateTime? End)>();
        foreach (var job in _state.Jobs.Where(j => j.IsActive))
            running.Add((job, job.State == JobState.Running && job.Started + Usual(job) is { } end && end > now ? end : null));

        var online = _state.Devices.Where(d => !d.Paused && _status(d).Online).ToDictionary(d => d.Id);
        var waiting = _state.Jobs.Where(j => j is { State: JobState.Queued, OnHold: false, NeedsApproval: false, MaxCpu: null, MaxGpu: null, MinFreeMemoryGb: null }
            && online.ContainsKey(j.DeviceId) && !GroupPaused(j.Group)).ToList();
        var unmet = _state.Jobs.Where(j => j.State != JobState.Succeeded).Select(j => j.Id).ToHashSet();
        for (var time = now; waiting.Count > 0;)
        {
            DateTime? next = null;
            void Consider(DateTime? at) { if (at > time && (next is null || at < next)) next = at; }
            var room = new Room(running.Select(r => r.Job));
            foreach (var job in waiting.ToList())
            {
                var ready = job.RetryAt > job.NotBefore || job.NotBefore is null ? job.RetryAt : job.NotBefore;
                if (ready > time) { Consider(ready); continue; }
                if (job.AfterJobId is { } after && unmet.Contains(after) || room.Reason(job, online[job.DeviceId], FindDevice) is not null) continue;
                starts[job.Id] = time;
                waiting.Remove(job);
                room.Add(job);
                running.Add((job, time + Usual(job)));
            }
            foreach (var r in running) Consider(r.End);
            if (next is not { } then) break;
            time = then;
            foreach (var r in running.Where(r => r.End <= time)) unmet.Remove(r.Job.Id); // expected to succeed
            running.RemoveAll(r => r.End <= time);
        }
        return starts;
    }

    string? LoadReason(Job job, Device device)
    {
        if (job.MaxCpu is null && job.MaxGpu is null && job.MinFreeMemoryGb is null) return null;
        // Give the last job time to show up in the readings before letting another one in.
        if (_lastStart.TryGetValue(device.Id, out var last) && DateTime.Now - last < SettleTime) return "Checking the load";
        if (_load(device) is not { } load) return "Checking the load";
        if (job.MaxCpu is { } cpu)
        {
            if (load.Cpu is not { } value) return $"CPU use can't be read on {device.Name}";
            if (value >= cpu) return $"Waiting for CPU below {cpu:0}% (now {value:0}%)";
        }
        if (job.MaxGpu is { } gpu)
        {
            if (load.Gpu is not { } value) return $"GPU use can't be read on {device.Name}";
            if (value >= gpu) return $"Waiting for GPU below {gpu:0}% (now {value:0}%)";
        }
        if (job.MinFreeMemoryGb is { } memory)
        {
            if (load.FreeMemoryGb is not { } value) return $"Memory can't be read on {device.Name}";
            if (value < memory) return $"Waiting for {memory:0.#} GB free memory (now {value:0.#})";
        }
        return null;
    }

    void Start(Job job, Device device)
    {
        (job.State, job.Started, job.Finished, job.RetryAt) = (JobState.Running, DateTime.Now, null, null);
        (job.ExitCode, job.Message, job.WaitingFor) = (null, "", "");
        job.Attempt++;
        _lastStart[device.Id] = DateTime.Now;
        JobRun run;
        try
        {
            if (job.Attempt > 1) File.AppendAllText(LogPath(job.Id), $"\n--- Attempt {job.Attempt} ---\n");
            run = new JobRun(Launching.Plan(job, device, _tools, _scripts), LogPath(job.Id), device.Name,
                job.TimeoutMinutes is > 0 and var m ? TimeSpan.FromMinutes(m) : null, job.MaxMemoryGb);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            (job.State, job.Finished, job.Message) = (JobState.Failed, DateTime.Now, e.Message);
            End(job);
            return;
        }
        _runs[job.Id] = run;
        if (_usage.TryGetValue(job.Id, out var track)) track.Restart(); else _usage[job.Id] = new UsageTrack();
        new Thread(() => Run(job.Id, run)) { IsBackground = true, Name = "Job " + job.Name }.Start();
    }

    void Run(Guid id, JobRun run)
    {
        RunResult result;
        try { result = run.Execute(); }
        catch (Exception e) { result = new RunResult(JobState.Failed, null, "RigQueue hit a problem running this: " + e.Message, default); }

        lock (_lock)
        {
            _runs.Remove(id);
            if (_usage.TryGetValue(id, out var track)) track.Save(UsagePath(id));
            _stoppedBy.Remove(id, out var stopper);
            if (_closing || Find(id) is not { } job) return;
            (job.State, job.Finished, job.ExitCode, job.Message) = (result.State, DateTime.Now, result.ExitCode, result.Message);
            (job.CpuSeconds, job.PeakUsed, job.PeakReserved) = result.Usage;
            if (stopper is not null && result.State == JobState.Cancelled) job.Message = result.Message.Replace("You stopped it.", $"{stopper} stopped it.");
            if (result.State == JobState.Succeeded) _state.Durations[DurationKey(job)] = (job.Finished!.Value - job.Started!.Value).TotalSeconds;
            if (result.State is JobState.Failed or JobState.TimedOut && job.Attempt <= job.Retries)
            {
                job.State = JobState.Queued;
                job.RetryAt = DateTime.Now.AddSeconds(Math.Min(60, 5 * Math.Pow(2, job.Attempt - 1)));
            }
            else
            {
                _usage.Remove(id);
                End(job);
            }
            Schedule(out _);
            Save();
        }
        Announce();
    }

    void Save()
    {
        try
        {
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_state, Json));
            File.Move(temp, _file, true);
            SaveError = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SaveError = e.Message; }
    }

    /// <summary>Set while the queue can't be written to disk.</summary>
    public string? SaveError { get; private set; }

    /// <summary>Stops all running jobs and saves. They are listed as interrupted next time.</summary>
    public void Dispose()
    {
        List<JobRun> runs;
        lock (_lock)
        {
            if (_closing) return;
            Save();
            _closing = true;
            runs = [.. _runs.Values];
        }
        _timer.Dispose();
        foreach (var run in runs) run.Cancel();
        SpinWait.SpinUntil(() => { lock (_lock) return _runs.Count == 0; }, 8000);
    }
}
