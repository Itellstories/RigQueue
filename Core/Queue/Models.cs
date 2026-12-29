using System.Text.Json.Serialization;

namespace RigQueue.Core.Queue;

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

    /// <summary>The project it belongs to; empty for none. A group can be paused as a whole.</summary>
    public string Group { get; set; } = "";
    /// <summary>Things it needs to itself, such as "emulator". Jobs that use the same thing never overlap. Replace the array, don't change it.</summary>
    public string[] Uses { get; set; } = [];

    /// <summary>A <see cref="RepeatRule"/> as text; empty for a job that runs once.</summary>
    public string Repeat { get; set; } = "";
    /// <summary>Shared by all runs of one repeating job.</summary>
    public Guid? Series { get; set; }

    // when it may start
    public bool OnHold { get; set; }
    public Guid? AfterJobId { get; set; }
    public DateTime? NotBefore { get; set; }
    public double? MaxCpu { get; set; }
    public double? MaxGpu { get; set; }
    public double? MinFreeMemoryGb { get; set; }

    // what to do when it misbehaves
    public double? TimeoutMinutes { get; set; }
    public double? MaxMemoryGb { get; set; }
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
    /// <summary>The most physical memory it was seen using; 0 when it wasn't measured, as in jobs from before version 2.2.1.</summary>
    public ulong PeakUsed { get; set; }
    /// <summary>The most memory it had reserved, which can be far more than it used. Saved under its older name.</summary>
    [JsonPropertyName("PeakMemory")] public ulong PeakReserved { get; set; }

    [JsonIgnore] public bool IsActive => State is JobState.Running or JobState.Paused;
    [JsonIgnore] public bool IsFinished => !IsActive && State != JobState.Queued;
    /// <summary>Why a queued job has not started yet. Filled in by the scheduler.</summary>
    [JsonIgnore] public string WaitingFor { get; set; } = "";

    /// <summary>Whether the command itself runs on another device, where this PC can't measure it.</summary>
    public bool RunsElsewhere(Device device) => device.Kind == DeviceKind.Ssh || device.Kind == DeviceKind.Android && Shell == ShellKind.Device;

    /// <summary>Settings that can't work together, in words; null when it's fine.</summary>
    public string? Conflict(Device device) =>
        MaxMemoryGb is not null && RunsElsewhere(device) ? $"A memory limit only works for commands that run on this PC, not on {device.Name}."
        : Repeat.Length > 0 && AfterJobId is not null ? "A repeating job can't also wait for another job. Choose one of them." : null;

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

public sealed class Preferences
{
    /// <summary>Closing the window leaves the queue running behind the icon by the clock.</summary>
    public bool KeepRunning { get; set; } = true;
    public bool ToldAboutIcon { get; set; }
    public bool NotifyFailed { get; set; } = true;
    public bool NotifyDone { get; set; } = true;

    public Preferences Clone() => (Preferences)MemberwiseClone();
}

public sealed class RigState
{
    public Preferences Preferences { get; set; } = new();
    public List<string> PausedGroups { get; set; } = [];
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
