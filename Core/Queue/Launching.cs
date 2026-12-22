using System.Text;
using System.Text.RegularExpressions;

namespace TaskDeck.Core.Queue;

public enum RemoteSignal { Stop, Pause, Resume }

/// <summary>Exactly what to start for a job.</summary>
/// <param name="Remote">The command runs on another device, which reports its process id and exit code in marker lines.</param>
/// <param name="Signal">Builds the command that stops, pauses or resumes the remote process; null when that isn't possible.</param>
public sealed record LaunchPlan(string CommandLine, string? WorkingDir, Dictionary<string, string> Environment,
    bool Remote = false, Func<int, RemoteSignal, string?>? Signal = null);

/// <summary>Finds the command-line tools used to reach other devices.</summary>
public sealed class Tools
{
    public string Ssh { get; init; } = Path.Combine(Environment.SystemDirectory, @"OpenSSH\ssh.exe");
    public string? Adb { get; init; } = FindAdb();

    static string? FindAdb()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" }
            .Select(Environment.GetEnvironmentVariable).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.Combine(p!, "platform-tools"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Android\Sdk\platform-tools"))
            .Append(Path.Combine(home, "platform-tools"))
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return candidates.Where(Path.IsPathFullyQualified).Select(dir => Path.Combine(dir, "adb.exe")).FirstOrDefault(File.Exists);
    }
}

public static partial class Launching
{
    public const string PidMarker = "__TD_PID=", ExitMarker = "__TD_EXIT=";

    public static LaunchPlan Plan(Job job, Device device, Tools tools, string scriptDir)
    {
        var env = new Dictionary<string, string>
        {
            ["TASKDECK_JOB"] = job.Name,
            ["TASKDECK_DEVICE"] = device.Name,
            ["PYTHONUNBUFFERED"] = "1", // so progress shows up as it happens
            ["PYTHONIOENCODING"] = "utf-8"
        };
        switch (device.Kind)
        {
            case DeviceKind.Ssh:
                return new LaunchPlan(SshCommand(device, tools, RemoteCommand(job, device)), null, env, true,
                    (pid, signal) => RemoteSignalCommand(device.Os, pid, signal) is { } c ? SshCommand(device, tools, c) : null);

            case DeviceKind.Android when job.Shell == ShellKind.Device:
                return new LaunchPlan(AdbShell(device, tools, PosixScript(job)), null, env, true,
                    (pid, signal) => AdbShell(device, tools, RemoteSignalCommand(RemoteOs.Posix, pid, signal)!));

            case DeviceKind.Android:
                env["ANDROID_SERIAL"] = device.HardwareId; // adb and Gradle then pick this phone by themselves
                if (tools.Adb is { } adb) env["PATH"] = Path.GetDirectoryName(adb) + ";" + Environment.GetEnvironmentVariable("PATH");
                break;

            case DeviceKind.Attached:
                env["TASKDECK_DEVICE_ID"] = device.HardwareId;
                if (device.SerialPort.Length > 0) env["TASKDECK_PORT"] = device.SerialPort;
                break;
        }
        return new LaunchPlan(LocalCommand(job, scriptDir, env), job.WorkingDir, env);
    }

    // ---- this PC ----

    static string LocalCommand(Job job, string scriptDir, Dictionary<string, string> env)
    {
        var system = Environment.SystemDirectory;
        if (job.Shell == ShellKind.PowerShell)
        {
            // The last statement decides the result, as it would at a prompt.
            var script = "$ProgressPreference='SilentlyContinue'\n[Console]::OutputEncoding=New-Object Text.UTF8Encoding $false\n" +
                         job.Command + "\n$__ok=$?\nif($__ok){exit 0}elseif($LASTEXITCODE){exit $LASTEXITCODE}else{exit 1}";
            var line = $"\"{system}\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoLogo -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand {Encode(script)}";
            return line.Length < 32000 ? line : throw new InvalidOperationException("The script is too long to pass to PowerShell. Save it as a .ps1 file and run that file instead.");
        }
        var command = job.Command.Trim();
        if (!command.Contains('\n') && command.Length < 7500)
        {
            // cmd picks its output encoding when it starts, so UTF-8 has to be on before the cmd that runs the command.
            // Delayed expansion (!name!) hands the text over untouched: the outer cmd never interprets it.
            env["TASKDECK_COMMAND"] = command;
            return $"\"{system}\\cmd.exe\" /d /v:on /s /c \"chcp 65001>nul & \"{system}\\cmd.exe\" /d /v:off /s /c \"!TASKDECK_COMMAND!\"\"";
        }
        Directory.CreateDirectory(scriptDir);
        var file = Path.Combine(scriptDir, job.Id.ToString("N") + ".cmd");
        File.WriteAllText(file, "@echo off\r\nchcp 65001>nul\r\n" + command.ReplaceLineEndings("\r\n") + "\r\n", new UTF8Encoding(false));
        return $"\"{system}\\cmd.exe\" /d /s /c \"\"{file}\"\"";
    }

    static string Encode(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    // ---- other devices ----

    static string RemoteCommand(Job job, Device device) => device.Os switch
    {
        RemoteOs.Windows => WindowsScript(job),
        RemoteOs.Posix => PosixScript(job),
        _ => throw new InvalidOperationException($"{device.Name} hasn't connected yet, so its system type is unknown.")
    };

    /// <summary>
    /// "exec" keeps the process id of the login shell, which leads its own process group on ssh and adb alike,
    /// so signalling the group reaches everything the command started.
    /// </summary>
    static string PosixScript(Job job)
    {
        var sb = new StringBuilder($"echo {PidMarker}$$\n");
        var dir = job.WorkingDir.Trim();
        if (dir is "~") dir = "";
        if (dir.StartsWith("~/")) sb.Append($"cd \"$HOME\"/{Sq(dir[2..])} || exit 1\n");
        else if (dir.Length > 0) sb.Append($"cd {Sq(dir)} || exit 1\n");
        sb.Append("(\n").Append(job.Command.ReplaceLineEndings("\n")).Append("\n)\nrc=$?\n").Append($"printf '\\n{ExitMarker}%s\\n' \"$rc\"\nexit \"$rc\"");
        return "exec sh -c " + Sq(sb.ToString());
    }

    static string WindowsScript(Job job)
    {
        var sb = new StringBuilder("$ProgressPreference='SilentlyContinue'\n[Console]::OutputEncoding=New-Object Text.UTF8Encoding $false\n");
        sb.Append($"[Console]::WriteLine(\"{PidMarker}$PID\")\n");
        if (job.WorkingDir.Trim() is { Length: > 0 } dir) sb.Append($"Set-Location -LiteralPath {Psq(dir)} -ErrorAction Stop\n");
        if (job.Shell == ShellKind.PowerShell)
            sb.Append("$global:LASTEXITCODE=0\n& {\n").Append(job.Command).Append("\n$script:__ok=$?\n}\n$rc=if($__ok){0}elseif($LASTEXITCODE){$LASTEXITCODE}else{1}\n");
        else
            sb.Append("$f=[IO.Path]::Combine([IO.Path]::GetTempPath(),[Guid]::NewGuid().ToString('N')+'.cmd')\n")
              .Append($"[IO.File]::WriteAllText($f,{Psq("@echo off\r\nchcp 65001>nul\r\n" + job.Command.ReplaceLineEndings("\r\n") + "\r\n")})\n")
              .Append("& cmd.exe /d /c $f\n$rc=$LASTEXITCODE\nRemove-Item -LiteralPath $f -ErrorAction SilentlyContinue\n");
        sb.Append($"[Console]::WriteLine(\"`n{ExitMarker}$rc\")\nexit $rc");
        var line = "powershell -NoLogo -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand " + Encode(sb.ToString());
        return line.Length < 8000 ? line : throw new InvalidOperationException("The command is too long to send to a Windows computer. Save it as a script there and run that instead.");
    }

    static string? RemoteSignalCommand(RemoteOs os, int pid, RemoteSignal signal) => (os, signal) switch
    {
        (RemoteOs.Posix, RemoteSignal.Stop) => $"kill -TERM -{pid} 2>/dev/null; sleep 2; kill -KILL -{pid} 2>/dev/null; true",
        (RemoteOs.Posix, RemoteSignal.Pause) => $"kill -STOP -{pid}",
        (RemoteOs.Posix, RemoteSignal.Resume) => $"kill -CONT -{pid}",
        (RemoteOs.Windows, RemoteSignal.Stop) => $"taskkill /PID {pid} /T /F",
        _ => null
    };

    public static string SshCommand(Device d, Tools tools, string remote)
    {
        if (CheckSsh(d) is { } problem) throw new InvalidOperationException(problem);
        var args = new List<string>
        {
            tools.Ssh, "-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3", "-p", d.Port.ToString()
        };
        if (d.KeyFile.Trim().Length > 0) args.AddRange(["-i", d.KeyFile.Trim()]);
        args.AddRange(["--", SshTarget(d), remote]);
        return string.Join(' ', args.Select(Arg));
    }

    public static string SshTarget(Device d) => d.User.Trim().Length > 0 ? $"{d.User.Trim()}@{d.Host.Trim()}" : d.Host.Trim();

    /// <summary>Returns what is wrong with the connection details, or null. Also keeps them from being read as ssh options.</summary>
    public static string? CheckSsh(Device d)
    {
        if (!HostPattern().IsMatch(d.Host.Trim())) return "Enter a host name or IP address, such as 192.168.1.20.";
        if (d.User.Trim().Length > 0 && !UserPattern().IsMatch(d.User.Trim())) return "The user name has characters that can't be used.";
        if (d.Port is < 1 or > 65535) return "The port must be between 1 and 65535.";
        if (d.KeyFile.Trim().Length > 0 && !File.Exists(d.KeyFile.Trim())) return "The key file doesn't exist.";
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_\[:][A-Za-z0-9_.:%\]\-]*$")] private static partial Regex HostPattern();
    [GeneratedRegex(@"^[A-Za-z0-9_.][A-Za-z0-9_.\\\-]*$")] private static partial Regex UserPattern();

    public static string AdbShell(Device d, Tools tools, string remote) => AdbCommand(d, tools, "shell", remote);

    public static string AdbCommand(Device d, Tools tools, params string[] args) =>
        string.Join(' ', new[] { tools.Adb ?? throw new InvalidOperationException("adb.exe wasn't found. Install the Android SDK platform tools."), "-s", d.HardwareId }.Concat(args).Select(Arg));

    // ---- quoting ----

    static string Sq(string s) => "'" + s.Replace("'", @"'\''") + "'";
    static string Psq(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>Quotes one argument the way Windows programs split their command line.</summary>
    public static string Arg(string s)
    {
        if (s.Length > 0 && s.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return s;
        var sb = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in s)
        {
            if (c == '\\') { slashes++; continue; }
            sb.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }
}

/// <summary>Takes the marker lines out of a remote command's output and remembers what they said.</summary>
public sealed class MarkerFilter
{
    readonly StringBuilder _line = new();
    bool _midLine;

    public int Pid { get; private set; }
    public int? ExitCode { get; private set; }

    public string Feed(string text)
    {
        var output = new StringBuilder();
        foreach (var c in text)
        {
            _line.Append(c);
            if (c == '\n')
            {
                if (_midLine || !Take(_line.ToString().Trim())) output.Append(_line);
                _line.Clear();
                _midLine = false;
            }
        }
        // Show an unfinished line at once, unless it could still turn into a marker.
        if (_line.Length > 0 && (_midLine || !CouldBeMarker(_line.ToString()))) output.Append(Flush());
        return output.ToString();
    }

    public string Flush()
    {
        var rest = _line.ToString();
        _line.Clear();
        _midLine = true;
        return rest;
    }

    static bool CouldBeMarker(string s) => s.StartsWith("__TD_") || "__TD_".StartsWith(s);

    bool Take(string line)
    {
        if (Pid == 0 && line.StartsWith(Launching.PidMarker) && int.TryParse(line[Launching.PidMarker.Length..], out var pid) && pid > 1) { Pid = pid; return true; }
        if (line.StartsWith(Launching.ExitMarker) && int.TryParse(line[Launching.ExitMarker.Length..], out var code)) { ExitCode = code; return true; }
        return false;
    }
}
