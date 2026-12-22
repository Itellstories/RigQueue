using System.Text.Json.Serialization;

namespace TaskDeck.Core.Queue;

public enum JobState { Queued, Running, Paused, Succeeded, Failed, TimedOut, Cancelled, Interrupted, Skipped }

/// <summary>Device means the target's own shell: sh on a phone or a Linux/Mac computer, cmd on a Windows one.</summary>
public enum ShellKind { Cmd, PowerShell, Device }

public enum DeviceKind { ThisPc, Ssh, Android, Attached }

public enum RemoteOs { Unknown, Posix, Windows }

public sealed class Job
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public ShellKind Shell { get; set; }
    public string WorkingDir { get; set; } = "";
    public string DeviceId { get; set; } = Device.ThisPcId;

    /// <summary>The AI app or program that added it; empty when it was added in the window.</summary>
    public string AddedBy { get; set; } = "";
    /// <summary>Never starts until someone approves it in the window.</summary>
    public bool NeedsApproval { get; set; }

    // when it may start
    public bool OnHold { get; set; }
    public Guid? AfterJobId { get; set; }
    public DateTime? NotBefore { get; set; }
    public double? MaxCpu { get; set; }
    public double? MaxGpu { get; set; }
    public double? MinFreeMemoryGb { get; set; }

    // what to do when it misbehaves
    public double? TimeoutMinutes { get; set; }
    public int Retries { get; set; }

    // what happened
    public JobState State { get; set; }
    public int Attempt { get; set; }
    public DateTime Created { get; set; } = DateTime.Now;
    public DateTime? Started { get; set; }
    public DateTime? Finished { get; set; }
    public DateTime? RetryAt { get; set; }
    public int? ExitCode { get; set; }
    public string Message { get; set; } = "";
    public double CpuSeconds { get; set; }
    public ulong PeakMemory { get; set; }

    [JsonIgnore] public bool IsActive => State is JobState.Running or JobState.Paused;
    [JsonIgnore] public bool IsFinished => !IsActive && State != JobState.Queued;
    /// <summary>Why a queued job has not started yet. Filled in by the scheduler.</summary>
    [JsonIgnore] public string WaitingFor { get; set; } = "";

    public Job Clone() => (Job)MemberwiseClone();
}

public sealed class Device
{
    public const string ThisPcId = "this-pc";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public DeviceKind Kind { get; set; }
    public int Slots { get; set; } = 1;
    public bool Paused { get; set; }

    // SSH
    public string Host { get; set; } = "";
    public string User { get; set; } = "";
    public int Port { get; set; } = 22;
    public string KeyFile { get; set; } = "";
    public RemoteOs Os { get; set; }

    /// <summary>adb serial number for a phone, Windows device instance id for attached hardware.</summary>
    public string HardwareId { get; set; } = "";
    public string SerialPort { get; set; } = "";

    public Device Clone() => (Device)MemberwiseClone();
}

public sealed record DeviceStatus(bool Online, string Message)
{
    public string System { get; init; } = "";
    public double? Cpu { get; init; }
    public ulong MemTotal { get; init; }
    public ulong MemAvailable { get; init; }
    public TimeSpan? Uptime { get; init; }
    public int? Battery { get; init; }
    public double? MemPercent => MemTotal == 0 ? null : 100.0 * (MemTotal - MemAvailable) / MemTotal;
}

/// <summary>What the scheduler compares start conditions with. Null means "not measured on that device".</summary>
public sealed record Load(double? Cpu, double? Gpu, double? FreeMemoryGb);

/// <summary>A program that has used the queue from outside the window. It names itself.</summary>
public sealed class OutsideApp
{
    public string Name { get; set; } = "";
    public DateTime LastSeen { get; set; }

    public OutsideApp Clone() => (OutsideApp)MemberwiseClone();
}

public sealed class DeckState
{
    public bool OutsideAccess { get; set; } = true;
    /// <summary>Jobs added by programs wait for approval in the window. Off, because the app that adds them has usually asked already.</summary>
    public bool ApproveFirst { get; set; }
    public List<OutsideApp> OutsideApps { get; set; } = [];
    public bool QueuePaused { get; set; }
    public List<Job> Jobs { get; set; } = [];
    public List<Device> Devices { get; set; } = [];
    /// <summary>Last successful run time in seconds per device and command, used to estimate time left.</summary>
    public Dictionary<string, double> Durations { get; set; } = [];
}
