using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace RigQueue.Core.Monitoring;

public sealed record ProcessSample
{
    public required int Pid { get; init; }
    public required int ParentPid { get; init; }
    public required long CreateTime { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Path { get; init; }
    public required string User { get; init; }
    public required int SessionId { get; init; }
    public required bool IsApp { get; init; }
    public required string WindowTitle { get; init; }
    public required bool Suspended { get; init; }
    public required double Cpu { get; init; }
    public required ulong Memory { get; init; }
    /// <summary>Memory it has asked for, including what Windows compressed or moved to disk because it was idle.</summary>
    public ulong Reserved { get; init; }
    public required double IoBps { get; init; }
    public required double Gpu { get; init; }
    public required ulong GpuMemory { get; init; }
    public required int Threads { get; init; }
    public required int Handles { get; init; }
    /// <summary>How long RigQueue has seen it do next to nothing. Time the PC was asleep doesn't count.</summary>
    public TimeSpan Idle { get; init; }
    public (int, long) Key => (Pid, CreateTime);
}

/// <summary>Reads every process in one kernel call, so protected processes are included without administrator rights.</summary>
public sealed class ProcessSampler
{
    sealed record Details(string Path, string Description, string User);

    /// <summary>Tells quiet from busy by the average of about a minute, so a short blip doesn't count and steady light work does.</summary>
    public sealed class Activity
    {
        double _thread, _io, _gpu;
        public TimeSpan Idle { get; private set; }

        /// <param name="thread">Percent of one processor thread.</param>
        public TimeSpan Add(double seconds, double thread, double ioBps, double gpu)
        {
            seconds = Math.Clamp(seconds, 0, 5); // a long gap means the PC slept
            var weight = 1 - Math.Exp(-seconds / 60);
            _thread += (thread - _thread) * weight;
            _io += (ioBps - _io) * weight;
            _gpu += (gpu - _gpu) * weight;
            return Idle = _thread >= 2 || _io >= 50_000 || _gpu >= 1 ? TimeSpan.Zero : Idle + TimeSpan.FromSeconds(seconds);
        }
    }

    readonly Dictionary<(int, long), (long Cpu, long Io)> _last = [];
    readonly Dictionary<(int, long), Details> _details = [];
    readonly Dictionary<string, string> _descriptions = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(int, long), Activity> _activity = [];
    long _lastTicks;
    byte[] _buffer = new byte[1 << 20];

    public unsafe List<ProcessSample> Sample(Dictionary<int, (double Usage, ulong Memory)> gpu)
    {
        int needed;
        while (NtQuerySystemInformation(5, _buffer, _buffer.Length, out needed) == unchecked((int)0xC0000004))
            _buffer = new byte[needed + (1 << 18)];

        var ticks = Stopwatch.GetTimestamp();
        var elapsed = _lastTicks == 0 ? 0 : (double)(ticks - _lastTicks) / Stopwatch.Frequency;
        _lastTicks = ticks;
        var windows = AppWindows();
        var result = new List<ProcessSample>(400);
        var seen = new HashSet<(int, long)>();

        fixed (byte* start = _buffer)
        {
            // Offsets are the x64 SYSTEM_PROCESS_INFORMATION layout, unchanged since Windows Vista.
            for (var p = start; ;)
            {
                var pid = (int)*(long*)(p + 80);
                if (pid != 0) // 0 is the idle "process"
                {
                    var created = *(long*)(p + 32);
                    var key = (pid, created);
                    seen.Add(key);
                    var cpu = *(long*)(p + 40) + *(long*)(p + 48);
                    var io = *(long*)(p + 232) + *(long*)(p + 240);
                    var threads = *(int*)(p + 4);
                    var nameLength = *(ushort*)(p + 56);
                    var name = nameLength == 0 ? "System" : new string(*(char**)(p + 64), 0, nameLength / 2);

                    double cpuPercent = 0, ioBps = 0;
                    if (elapsed > 0 && _last.TryGetValue(key, out var last))
                    {
                        cpuPercent = Math.Clamp((cpu - last.Cpu) / 1e7 / elapsed / Environment.ProcessorCount * 100, 0, 100);
                        ioBps = Math.Max(0, io - last.Io) / elapsed;
                    }
                    _last[key] = (cpu, io);

                    if (!_details.TryGetValue(key, out var d)) _details[key] = d = ReadDetails(pid, name);
                    var g = gpu.GetValueOrDefault(pid);
                    windows.TryGetValue(pid, out var title);
                    if (!_activity.TryGetValue(key, out var activity)) _activity[key] = activity = new Activity();
                    var idle = activity.Add(elapsed, cpuPercent * Environment.ProcessorCount, ioBps, g.Usage);
                    result.Add(new ProcessSample
                    {
                        Pid = pid, ParentPid = (int)*(long*)(p + 88), CreateTime = created, Name = name,
                        Description = d.Description, Path = d.Path, User = d.User,
                        SessionId = *(int*)(p + 100), IsApp = title is not null, WindowTitle = title ?? "",
                        Suspended = AllSuspended(p + 256, threads),
                        Cpu = cpuPercent, Memory = (ulong)*(long*)(p + 8), Reserved = (ulong)*(long*)(p + 200), IoBps = ioBps, Gpu = g.Usage, GpuMemory = g.Memory,
                        Threads = threads, Handles = *(int*)(p + 96), Idle = idle
                    });
                }
                var next = *(uint*)p;
                if (next == 0) break;
                p += next;
            }
        }
        foreach (var gone in _last.Keys.Where(k => !seen.Contains(k)).ToList()) { _last.Remove(gone); _details.Remove(gone); _activity.Remove(gone); }
        return result;
    }

    static readonly object SumLock = new();
    static byte[] _sumBuffer = new byte[1 << 20];

    /// <summary>Physical memory these processes have to themselves right now, in bytes: the same number the process list shows.</summary>
    public static unsafe ulong MemoryInUse(int[] pids)
    {
        if (pids.Length == 0) return 0;
        var wanted = pids.ToHashSet();
        ulong sum = 0;
        lock (SumLock)
        {
            int status, needed;
            while ((status = NtQuerySystemInformation(5, _sumBuffer, _sumBuffer.Length, out needed)) == unchecked((int)0xC0000004))
                _sumBuffer = new byte[needed + (1 << 18)];
            if (status < 0) return 0;
            fixed (byte* start = _sumBuffer)
                for (var p = start; ; p += *(uint*)p)
                {
                    if (wanted.Contains((int)*(long*)(p + 80))) sum += (ulong)*(long*)(p + 8);
                    if (*(uint*)p == 0) break;
                }
        }
        return sum;
    }

    static unsafe bool AllSuspended(byte* thread, int count)
    {
        if (count == 0) return false;
        for (var i = 0; i < count; i++, thread += 80)
            if (*(uint*)(thread + 68) != 5 || *(uint*)(thread + 72) != 5) return false; // waiting, reason "suspended"
        return true;
    }

    Details ReadDetails(int pid, string name)
    {
        string path = "", user = "";
        var handle = OpenProcess(0x1000, false, pid); // query limited information
        if (handle != 0)
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            if (QueryFullProcessImageNameW(handle, 0, sb, ref size)) path = sb.ToString();
            if (OpenProcessToken(handle, 8, out var token))
            {
                try
                {
                    using var identity = new WindowsIdentity(token);
                    user = identity.Name.Split('\\')[^1];
                }
                catch (Exception e) when (e is ArgumentException or UnauthorizedAccessException or System.Security.SecurityException or IdentityNotMappedException) { }
                CloseHandle(token);
            }
            CloseHandle(handle);
        }
        if (path.Length == 0) path = PathWithoutAccess(pid);
        var description = "";
        if (path.Length > 0 && !_descriptions.TryGetValue(path, out description!))
        {
            try { description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() ?? ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { description = ""; }
            _descriptions[path] = description;
        }
        return new Details(path, string.IsNullOrWhiteSpace(description) ? name : description, user);
    }

    /// <summary>The command a process was started with, or nothing when Windows won't say.</summary>
    public static unsafe string CommandLine(int pid)
    {
        var handle = OpenProcess(0x1000, false, pid);
        if (handle == 0) return "";
        try
        {
            NtQueryInformationProcess(handle, 60, null, 0, out var size); // 60 = command line, a UNICODE_STRING and its text
            if (size is <= 16 or > 1 << 17) return "";
            var buffer = new byte[size];
            fixed (byte* p = buffer)
                return NtQueryInformationProcess(handle, 60, p, size, out _) < 0 ? "" : new string(*(char**)(p + 8), 0, *(ushort*)p / 2);
        }
        finally { CloseHandle(handle); }
    }

    static readonly List<(string Device, string Letter)> Volumes = ReadVolumes();

    static List<(string, string)> ReadVolumes()
    {
        var list = new List<(string, string)>();
        foreach (var drive in Environment.GetLogicalDrives())
        {
            var target = new StringBuilder(512);
            if (QueryDosDeviceW(drive[..2], target, target.Capacity) != 0) list.Add((target + "\\", drive));
        }
        return list;
    }

    /// <summary>Windows tells anyone where a program file is, even for system processes that can't be opened.</summary>
    static unsafe string PathWithoutAccess(int pid)
    {
        var text = stackalloc char[1024];
        var query = stackalloc long[3]; // process id, then a UNICODE_STRING
        (query[0], query[1], query[2]) = (pid, 2048L << 16, (long)text);
        if (NtQuerySystemInformation(88, query, 24, out _) < 0) return "";
        var path = new string(text, 0, (ushort)query[1] / 2);
        foreach (var (device, letter) in Volumes)
            if (path.StartsWith(device, StringComparison.OrdinalIgnoreCase)) return letter + path[device.Length..];
        return "";
    }

    /// <summary>Processes that own a visible, titled, top-level window: what Task Manager calls apps.</summary>
    static Dictionary<int, string> AppWindows()
    {
        var map = new Dictionary<int, string>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, 4) != 0) return true; // 4 = owner
            if ((GetWindowLongW(hwnd, -20) & 0x80) != 0) return true; // tool window
            if (DwmGetWindowAttribute(hwnd, 14, out var cloaked, 4) == 0 && cloaked != 0) return true; // hidden store app
            var title = new StringBuilder(256);
            if (GetWindowTextW(hwnd, title, title.Capacity) == 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            map.TryAdd((int)pid, title.ToString());
            return true;
        }, 0);
        return map;
    }

    // ---- control ----

    /// <summary>Opens the exact process that was sampled; a reused id is rejected instead of hitting the wrong program.</summary>
    static IntPtr OpenChecked(ProcessSample process, uint access)
    {
        var handle = OpenProcess(access | 0x1000, false, process.Pid);
        if (handle == 0) throw new Win32Exception();
        if (GetProcessTimes(handle, out var created, out _, out _, out _) && created != process.CreateTime)
        {
            CloseHandle(handle);
            throw new InvalidOperationException("That process has already ended.");
        }
        return handle;
    }

    public static bool IsCritical(ProcessSample process)
    {
        if (process.Pid <= 4) return true;
        var handle = OpenProcess(0x1000, false, process.Pid);
        if (handle == 0) return false;
        var critical = IsProcessCritical(handle, out var c) && c;
        CloseHandle(handle);
        return critical;
    }

    public static void End(ProcessSample process)
    {
        if (IsCritical(process)) throw new InvalidOperationException($"Windows would crash without {process.Name}, so RigQueue won't end it.");
        var handle = OpenChecked(process, 1);
        try { if (!TerminateProcess(handle, 1)) throw new Win32Exception(); }
        finally { CloseHandle(handle); }
    }

    public static void SetSuspended(ProcessSample process, bool suspend)
    {
        if (IsCritical(process)) throw new InvalidOperationException($"Windows needs {process.Name}, so RigQueue won't suspend it.");
        var handle = OpenChecked(process, 0x800);
        try
        {
            var status = suspend ? NtSuspendProcess(handle) : NtResumeProcess(handle);
            if (status < 0) throw new InvalidOperationException($"Windows refused (status 0x{status:X8}).");
        }
        finally { CloseHandle(handle); }
    }

    public static void SetPriority(ProcessSample process, ProcessPriorityClass priority)
    {
        var handle = OpenChecked(process, 0x200);
        try { if (!SetPriorityClass(handle, (uint)priority)) throw new Win32Exception(); }
        finally { CloseHandle(handle); }
    }

    delegate bool EnumProc(IntPtr hwnd, nint param);
    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int infoClass, byte[] buffer, int size, out int needed);
    [DllImport("ntdll.dll")] static extern unsafe int NtQuerySystemInformation(int infoClass, long* buffer, int size, out int needed);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint QueryDosDeviceW(string device, StringBuilder target, int size);
    [DllImport("ntdll.dll")] static extern unsafe int NtQueryInformationProcess(IntPtr process, int infoClass, byte* buffer, int size, out int needed);
    [DllImport("ntdll.dll")] internal static extern int NtSuspendProcess(IntPtr handle);
    [DllImport("ntdll.dll")] internal static extern int NtResumeProcess(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)] internal static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] internal static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetPriorityClass(IntPtr process, uint priority);
    [DllImport("kernel32.dll")] static extern bool IsProcessCritical(IntPtr process, out bool critical);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, nint param);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
