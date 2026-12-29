using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace RigQueue.Core.Queue;

public sealed record RunResult(JobState State, int? ExitCode, string Message, JobUsage Usage);

/// <summary>What a job took on this PC. Reserved memory is what its programs asked Windows for, which can be far more than they use.</summary>
public readonly record struct JobUsage(double CpuSeconds, ulong PeakUsed, ulong PeakReserved);

/// <summary>One attempt at one job, from start to result.</summary>
public sealed class JobRun
{
    const long MaxLogBytes = 50L * 1024 * 1024;

    readonly LaunchPlan _plan;
    readonly string _logPath, _deviceName;
    readonly TimeSpan? _timeout;
    readonly double? _maxMemoryGb;
    readonly MarkerFilter _markers = new();
    readonly object _lock = new(), _pauseLock = new();
    ContainedProcess? _process;
    volatile bool _cancelled, _paused;
    ulong _inUse, _peakUsed;

    public JobRun(LaunchPlan plan, string logPath, string deviceName, TimeSpan? timeout, double? maxMemoryGb) =>
        (_plan, _logPath, _deviceName, _timeout, _maxMemoryGb) = (plan, logPath, deviceName, timeout, maxMemoryGb);

    public bool CanPause => !_plan.Remote || _markers.Pid != 0 && _plan.Signal?.Invoke(_markers.Pid, RemoteSignal.Pause) is not null;

    public int[] Pids() { lock (_lock) return _process?.Pids() ?? []; }

    public JobUsage Usage()
    {
        // For a remote job these would describe the local ssh or adb client, which is not what anyone wants to know.
        lock (_lock)
        {
            if (_plan.Remote || _process is null) return default;
            var (cpu, reserved) = _process.Usage();
            return new JobUsage(cpu, _peakUsed, reserved);
        }
    }

    /// <summary>CPU time so far, and memory in use and reserved now; null when it runs elsewhere or hasn't started.</summary>
    public (double CpuSeconds, double Memory, double Reserved)? Now()
    {
        lock (_lock) return _plan.Remote || _process is null ? null : (_process.Usage().CpuSeconds, _inUse, _process.Reserved());
    }

    /// <summary>Windows keeps no record of the most memory a whole job used, so it has to be looked at while the job runs.</summary>
    void Measure(ContainedProcess process)
    {
        var now = process.InUse();
        lock (_lock) (_inUse, _peakUsed) = (now, Math.Max(_peakUsed, now));
    }

    public void Cancel() => _cancelled = true;

    public bool SetPaused(bool pause)
    {
        lock (_pauseLock) // not _lock: reaching a remote device can take seconds
        {
            ContainedProcess? process;
            lock (_lock) process = _process;
            if (process is null || _paused == pause || !CanPause) return false;
            if (!_plan.Remote) process.SetSuspended(pause);
            else if (!SendSignal(pause ? RemoteSignal.Pause : RemoteSignal.Resume)) return false;
            _paused = pause;
            return true;
        }
    }

    bool SendSignal(RemoteSignal signal)
    {
        if (_markers.Pid == 0 || _plan.Signal?.Invoke(_markers.Pid, signal) is not { } command) return false;
        try
        {
            using var p = new ContainedProcess(command, null, null);
            return p.WaitForExit(15_000) && (p.ExitCode == 0 || signal == RemoteSignal.Stop);
        }
        catch (Win32Exception) { return false; }
    }

    public RunResult Execute()
    {
        ContainedProcess process;
        try { process = new ContainedProcess(_plan.CommandLine, _plan.WorkingDir, _plan.Environment); }
        catch (Win32Exception e)
        {
            var why = e.NativeErrorCode == 267 ? $"The folder {_plan.WorkingDir} doesn't exist." : e.Message;
            return new RunResult(JobState.Failed, null, "Couldn't start. " + why, default);
        }
        lock (_lock) _process = process;
        try
        {
            var pump = Task.Factory.StartNew(() => Pump(process), TaskCreationOptions.LongRunning);
            var active = TimeSpan.Zero; // time spent paused doesn't count towards the limit
            var clock = Stopwatch.StartNew();
            bool timedOut = false, tooBig = false;
            var stopReached = true;
            for (var round = 0; !process.WaitForExit(200); round++)
            {
                if (!_plan.Remote && (round < 10 || round % 5 == 0)) Measure(process); // often at first, so short jobs are seen too
                var step = clock.Elapsed;
                clock.Restart();
                if (!_paused) active += step;
                timedOut = !_cancelled && _timeout is { } limit && active >= limit;
                tooBig = !_cancelled && !timedOut && !_plan.Remote && _maxMemoryGb is { } most && process.Reserved() > most * (1 << 30);
                if (!_cancelled && !timedOut && !tooBig) continue;
                if (_plan.Remote) stopReached = SendSignal(RemoteSignal.Stop);
                process.Kill();
                process.WaitForExit(5000);
                break;
            }
            // A leftover background child can hold the output open after the command itself has ended.
            if (!pump.Wait(2000)) { process.Kill(); pump.Wait(2000); }

            var usage = Usage();
            var orphan = stopReached ? "" : $" RigQueue couldn't reach {_deviceName} to stop it, so it may still be running there.";
            if (_cancelled) return new RunResult(JobState.Cancelled, null, "You stopped it." + orphan, usage);
            if (timedOut) return new RunResult(JobState.TimedOut, null, $"Stopped after its {_timeout!.Value.TotalMinutes:0.##}-minute limit." + orphan, usage);
            if (tooBig) return new RunResult(JobState.Failed, null, $"Stopped because it reserved more than {_maxMemoryGb:0.##} GB of memory.", usage);

            var code = process.ExitCode;
            if (_plan.Remote)
            {
                if (_markers.ExitCode is { } remote) code = remote;
                else if (_markers.Pid == 0) return new RunResult(JobState.Failed, null, $"Couldn't run it on {_deviceName}. The output says why.", default);
                else return new RunResult(JobState.Failed, null, $"Lost the connection to {_deviceName}, so the result is unknown. It may still be running there.", default);
            }
            return code == 0
                ? new RunResult(JobState.Succeeded, 0, "", usage)
                : new RunResult(JobState.Failed, code, $"Ended with exit code {(code is < 0 or > 0xFFFFFF ? $"0x{code:X8}" : code.ToString())}.", usage);
        }
        finally
        {
            lock (_lock) _process = null;
            process.Dispose();
        }
    }

    void Pump(ContainedProcess process)
    {
        using var log = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[16 * 1024];
        var chars = new char[bytes.Length + 4];
        var full = false;

        void Write(string text)
        {
            if (full || text.Length == 0) return;
            log.Write(Encoding.UTF8.GetBytes(text));
            if (log.Length > MaxLogBytes) { full = true; log.Write("\n[Output passed 50 MB. The rest was not saved.]\n"u8); }
            log.Flush();
        }

        try
        {
            while (process.Output.Read(bytes) is > 0 and var got)
            {
                var text = new string(chars, 0, decoder.GetChars(bytes, 0, got, chars, 0));
                Write(_plan.Remote ? _markers.Feed(text) : text);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        if (_plan.Remote) Write(_markers.Flush());
    }
}
