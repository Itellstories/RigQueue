using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using RigQueue.Core.Monitoring;

namespace RigQueue.Core.Queue;

/// <summary>Knows which devices can be reached, and reads load from phones and SSH computers.</summary>
public sealed partial class DeviceWatcher : IDisposable
{
    // Prints one block of readings every few seconds until the connection closes.
    const string PosixProbe = """
        if command -v getprop >/dev/null 2>&1; then echo "sys Android $(getprop ro.build.version.release)"; else echo "sys $(uname -s) $(uname -r)"; fi
        if [ "$(uname -s)" = Darwin ]; then
          while :; do
            echo "MemTotal: $(($(sysctl -n hw.memsize)/1024)) kB"
            vm_stat | awk '/page size of/{s=$8} /Pages (free|inactive|speculative)/{gsub("\\.","",$NF); n+=$NF} END{printf "MemAvailable: %d kB\n", n*s/1024}'
            top -l 2 -n 0 -s 1 | grep 'CPU usage' | tail -n 1
            echo "boot $(sysctl -n kern.boottime | sed 's/^{ sec = \([0-9]*\).*/\1/') $(date +%s)"
            echo .; sleep 3
          done
        else
          while :; do
            grep '^cpu ' /proc/stat 2>/dev/null
            grep -E '^(MemTotal|MemFree|MemAvailable):' /proc/meminfo
            echo "up $(cat /proc/uptime 2>/dev/null)"
            command -v dumpsys >/dev/null 2>&1 && dumpsys battery 2>/dev/null | grep -E '^ *level:'
            echo .; sleep 3
          done
        fi
        """;

    const string WindowsProbe = """
        $ProgressPreference='SilentlyContinue'
        while($true){
          $o=Get-CimInstance Win32_OperatingSystem
          $c=(Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'").PercentProcessorTime
          [Console]::WriteLine("sys $($o.Caption)`ncpupct $c`nMemTotal: $($o.TotalVisibleMemorySize) kB`nMemAvailable: $($o.FreePhysicalMemory) kB`nup $([int]((Get-Date)-$o.LastBootUpTime).TotalSeconds)`n.")
          Start-Sleep 3
        }
        """;

    readonly Tools _tools;
    readonly Func<List<Device>> _devices;
    readonly Action<Device> _deviceFound;
    readonly Action<string, RemoteOs> _osFound;
    readonly object _lock = new();
    readonly Dictionary<string, DeviceStatus> _status = [];
    readonly Dictionary<string, (string Signature, CancellationTokenSource Stop)> _probes = [];
    readonly CancellationTokenSource _stop = new();
    readonly AutoResetEvent _wake = new(false);

    public IReadOnlyList<AttachedDevice> Attached { get; private set; } = [];
    /// <summary>A phone that is plugged in but hasn't allowed USB debugging from this PC.</summary>
    public string? PhoneNotice { get; private set; }

    public DeviceWatcher(Tools tools, Func<List<Device>> devices, Action<Device> deviceFound, Action<string, RemoteOs> osFound)
    {
        (_tools, _devices, _deviceFound, _osFound) = (tools, devices, deviceFound, osFound);
        new Thread(Run) { IsBackground = true, Name = "Devices" }.Start();
    }

    public DeviceStatus Status(Device device)
    {
        if (device.Kind == DeviceKind.ThisPc) return new DeviceStatus(true, "");
        lock (_lock) return _status.GetValueOrDefault(device.Id) ?? new DeviceStatus(false, $"Connecting to {device.Name}");
    }

    /// <summary>Check everything now instead of at the next interval.</summary>
    public void Refresh(string? reconnect = null)
    {
        lock (_lock)
            if (reconnect is not null && _probes.Remove(reconnect, out var probe)) { probe.Stop.Cancel(); _status.Remove(reconnect); }
        _wake.Set();
    }

    void Set(string id, DeviceStatus status, CancellationToken stop)
    {
        lock (_lock) if (!stop.IsCancellationRequested) _status[id] = status;
    }

    void Run()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { Check(); }
            catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException) { }
            WaitHandle.WaitAny([_wake, _stop.Token.WaitHandle], 4000);
        }
    }

    void Check()
    {
        Attached = AttachedDevices.List();
        var phones = ListPhones();
        foreach (var (serial, model, _) in phones.Where(p => p.State == "device"))
            if (_devices().All(d => d.Id != "adb:" + serial))
                _deviceFound(new Device { Id = "adb:" + serial, Kind = DeviceKind.Android, HardwareId = serial, Name = PhoneName(serial) ?? model, Slots = 1 });
        PhoneNotice = phones.Any(p => p.State == "unauthorized")
            ? "A phone is plugged in but hasn't allowed this PC yet. Unlock it and accept the USB debugging prompt." : null;

        var devices = _devices();
        foreach (var d in devices.Where(d => d.Kind == DeviceKind.Attached))
        {
            var present = Attached.Any(a => a.Id == d.HardwareId);
            Set(d.Id, new DeviceStatus(present, present ? "" : $"{d.Name} is not plugged in"), _stop.Token);
        }

        // One long-lived probe per phone and SSH computer.
        var wanted = new Dictionary<string, (string Signature, Device Device)>();
        foreach (var d in devices)
        {
            if (d.Kind == DeviceKind.Ssh) wanted[d.Id] = ($"{d.Host}|{d.User}|{d.Port}|{d.KeyFile}", d);
            else if (d.Kind == DeviceKind.Android)
            {
                var phone = phones.FirstOrDefault(p => p.Serial == d.HardwareId);
                if (phone.State == "device") wanted[d.Id] = (phone.Serial, d);
                else Set(d.Id, new DeviceStatus(false, phone.State == "unauthorized" ? $"{d.Name} hasn't allowed this PC yet" : $"{d.Name} is not plugged in"), _stop.Token);
            }
        }
        lock (_lock)
        {
            foreach (var (id, probe) in _probes.ToList())
                if (!wanted.TryGetValue(id, out var w) || w.Signature != probe.Signature)
                {
                    probe.Stop.Cancel();
                    _probes.Remove(id);
                }
            foreach (var (id, (signature, device)) in wanted)
            {
                if (_probes.ContainsKey(id)) continue;
                var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                _probes[id] = (signature, stop);
                new Thread(() => Probe(device, stop.Token)) { IsBackground = true, Name = "Probe " + device.Name }.Start();
            }
        }
    }

    List<(string Serial, string Model, string State)> ListPhones()
    {
        var list = new List<(string, string, string)>();
        if (_tools.Adb is null) return list;
        if (AskAdbServer() is not { } text)
        {
            // Started outside a job object on purpose: other tools share this server, so it has to outlive us.
            using var start = Process.Start(new ProcessStartInfo(_tools.Adb, "start-server") { CreateNoWindow = true, UseShellExecute = false });
            start?.WaitForExit(15_000);
            text = AskAdbServer() ?? "";
        }
        foreach (Match m in PhoneLine().Matches(text))
        {
            var serial = m.Groups[1].Value;
            if (serial.StartsWith("emulator-") && m.Groups[2].Value != "device") continue;
            var model = Regex.Match(m.Groups[3].Value, @"model:(\S+)");
            list.Add((serial, model.Success ? model.Groups[1].Value.Replace('_', ' ') : serial, m.Groups[2].Value));
        }
        return list;
    }

    /// <summary>The name its owner sees in the phone's settings.</summary>
    string? PhoneName(string serial)
    {
        var (code, text) = Capture(Launching.AdbShell(new Device { HardwareId = serial }, _tools, "settings get global device_name"), TimeSpan.FromSeconds(8), _stop.Token);
        var name = text.Trim();
        return code == 0 && name.Length is > 0 and <= 60 && name != "null" && !name.Contains('\n') ? name : null;
    }

    /// <summary>Asks the running adb server on this PC for its device list; null when no server is running.</summary>
    static string? AskAdbServer()
    {
        try
        {
            using var client = new TcpClient { ReceiveTimeout = 3000, SendTimeout = 3000 };
            client.Connect(System.Net.IPAddress.Loopback, 5037);
            using var stream = client.GetStream();
            stream.Write("000ehost:devices-l"u8);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var reply = reader.ReadToEnd(); // "OKAY", four hex digits of length, then the list
            return reply.StartsWith("OKAY") && reply.Length >= 8 ? reply[8..] : null;
        }
        catch (Exception e) when (e is SocketException or IOException) { return null; }
    }

    [GeneratedRegex(@"^(\S+)\s+(device|unauthorized|offline)\b(.*)$", RegexOptions.Multiline)]
    private static partial Regex PhoneLine();

    // ---- one device ----

    void Probe(Device device, CancellationToken stop)
    {
        var delay = 5;
        while (!stop.IsCancellationRequested)
        {
            var connected = false;
            var problem = "";
            try
            {
                var os = RemoteOs.Posix;
                if (device.Kind == DeviceKind.Ssh)
                {
                    (os, problem) = DetectOs(device, stop);
                    if (os != RemoteOs.Unknown) _osFound(device.Id, os);
                }
                if (os != RemoteOs.Unknown) (connected, problem) = Stream(device, os, stop);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException) { problem = e.Message; }
            if (stop.IsCancellationRequested) return;
            Set(device.Id, new DeviceStatus(false, connected ? $"Lost the connection to {device.Name}" : problem), stop);
            delay = connected ? 5 : Math.Min(delay * 2, 60);
            stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(delay));
        }
    }

    (RemoteOs, string) DetectOs(Device device, CancellationToken stop)
    {
        var (code, text) = Capture(Launching.SshCommand(device, _tools, "exec sh -c 'echo ok-$((40+2))'"), TimeSpan.FromSeconds(25), stop);
        if (code is null) return (RemoteOs.Unknown, $"{device.Name} didn't answer");
        if (code == 255) return (RemoteOs.Unknown, ExplainSsh(device, text));
        // Jobs rely on exactly this syntax. Asking for uname isn't enough: a Windows computer with Git installed has that too.
        return (text.Contains("ok-42") ? RemoteOs.Posix : RemoteOs.Windows, "");
    }

    static string ExplainSsh(Device device, string text)
    {
        if (text.Contains("Permission denied")) return $"{device.Name} refused the sign-in. Use Set up sign-in to add your key";
        if (text.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED")) return $"{device.Name}'s identity changed since last time. Check that it's really the same computer before connecting";
        if (text.Contains("Host key verification failed")) return $"This PC hasn't connected to {device.Name} before. Use Set up sign-in to confirm it";
        if (text.Contains("Could not resolve")) return $"No computer called {device.Host} was found";
        if (text.Contains("refused")) return $"{device.Name} is on, but its SSH server isn't running on port {device.Port}";
        if (text.Contains("timed out")) return $"{device.Name} didn't answer. It may be off or on another network";
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? $"Couldn't connect to {device.Name}";
    }

    (bool Connected, string Problem) Stream(Device device, RemoteOs os, CancellationToken stop)
    {
        var script = os == RemoteOs.Windows
            ? "powershell -NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsProbe))
            : "exec sh -c '" + PosixProbe.ReplaceLineEndings("\n").Replace("'", @"'\''") + "'";
        using var process = new ContainedProcess(device.Kind == DeviceKind.Android ? Launching.AdbShell(device, _tools, script) : Launching.SshCommand(device, _tools, script), null, null);
        using var kill = stop.Register(process.Kill);
        using var reader = new StreamReader(process.Output, Encoding.UTF8);
        var parser = new ProbeParser();
        var connected = false;
        var last = "";
        try
        {
            while (reader.ReadLine() is { } line)
            {
                if (line.Trim().Length > 0) last = line.Trim();
                if (parser.Feed(line) is not { } status) continue;
                connected = true;
                Set(device.Id, status, stop);
            }
        }
        catch (IOException) { }
        return (connected, last.Length > 0 ? last : $"{device.Name} didn't answer");
    }

    static (int? Code, string Text) Capture(string command, TimeSpan timeout, CancellationToken stop)
    {
        using var process = new ContainedProcess(command, null, null);
        using var kill = stop.Register(process.Kill);
        // adb leaves its server running with our output handle, so read until the command itself ends, not until the pipe closes.
        var text = new StringBuilder();
        var read = Task.Factory.StartNew(() =>
        {
            var buffer = new byte[4096];
            try { while (process.Output.Read(buffer) is > 0 and var n) lock (text) text.Append(Encoding.UTF8.GetString(buffer, 0, n)); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }, TaskCreationOptions.LongRunning);
        var ended = process.WaitForExit((int)timeout.TotalMilliseconds);
        var code = process.ExitCode;
        if (!ended) process.Kill();
        read.Wait(1000);
        lock (text) return (ended ? code : null, text.ToString());
    }

    public void Dispose() { _stop.Cancel(); }
}

/// <summary>Turns the readings a probe prints into a status. A single "." ends each block.</summary>
public sealed class ProbeParser
{
    string _system = "";
    double? _cpu;
    long _lastTotal, _lastIdle;
    ulong _total, _available, _free;
    TimeSpan? _uptime;
    int? _battery;

    public DeviceStatus? Feed(string raw)
    {
        var line = raw.Trim();
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        switch (parts[0])
        {
            case ".":
                return _total == 0 ? null : new DeviceStatus(true, "")
                {
                    System = _system, Cpu = _cpu, MemTotal = _total, MemAvailable = _available > 0 ? _available : _free, Uptime = _uptime, Battery = _battery
                };
            case "sys": _system = line[3..].Trim(); break;
            case "cpu":
                var ticks = parts.Skip(1).Take(8).Select(p => long.TryParse(p, out var v) ? v : 0).ToArray();
                if (ticks.Length < 4) break;
                var total = ticks.Sum();
                var idle = ticks[3] + (ticks.Length > 4 ? ticks[4] : 0);
                if (_lastTotal > 0 && total > _lastTotal) _cpu = Math.Clamp(100.0 * (1 - (double)(idle - _lastIdle) / (total - _lastTotal)), 0, 100);
                (_lastTotal, _lastIdle) = (total, idle);
                break;
            case "cpupct" when parts.Length > 1: _cpu = Number(parts[1]); break;
            case "CPU": // macOS: "CPU usage: 5.1% user, 9.8% sys, 85.0% idle"
                if (Regex.Match(line, @"([\d.]+)% idle") is { Success: true } m && Number(m.Groups[1].Value) is { } free) _cpu = 100 - free;
                break;
            case "MemTotal:": _total = Kb(parts); break;
            case "MemAvailable:": _available = Kb(parts); break;
            case "MemFree:": _free = Kb(parts); break;
            case "up" when parts.Length > 1 && Number(parts[1]) is { } s: _uptime = TimeSpan.FromSeconds(s); break;
            case "boot" when parts.Length > 2 && Number(parts[1]) is { } b && Number(parts[2]) is { } now: _uptime = TimeSpan.FromSeconds(Math.Max(0, now - b)); break;
            case "level:" when parts.Length > 1 && int.TryParse(parts[1], out var level): _battery = level; break;
        }
        return null;
    }

    static double? Number(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    static ulong Kb(string[] parts) => parts.Length > 1 && ulong.TryParse(parts[1], out var v) ? v * 1024 : 0;
}
