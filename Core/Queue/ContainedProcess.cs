using System.Collections;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using RigQueue.Core.Monitoring;

namespace RigQueue.Core.Queue;

/// <summary>
/// A child process inside a Windows job object. Everything it starts belongs to the same job object, so ending it ends
/// the whole tree, and Windows also ends the tree if RigQueue itself goes away.
/// </summary>
public sealed unsafe class ContainedProcess : IDisposable
{
    readonly IntPtr _job, _process;
    readonly AnonymousPipeServerStream _output;
    readonly object _lock = new();
    bool _disposed;

    public int Pid { get; }
    /// <summary>Standard output and standard error, in the order they were written.</summary>
    public Stream Output => _output;

    public ContainedProcess(string commandLine, string? workingDir, IReadOnlyDictionary<string, string>? environment)
    {
        _job = CreateJobObjectW(0, null);
        if (_job == 0) throw new Win32Exception();
        _output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable, 64 * 1024);
        IntPtr attributes = 0;
        var nul = INVALID;
        try
        {
            var limits = new ExtendedLimits { LimitFlags = 0x2000 }; // kill on close
            if (!SetInformationJobObject(_job, 9, &limits, (uint)sizeof(ExtendedLimits))) throw new Win32Exception();

            var inherit = new SecurityAttributes { Length = sizeof(SecurityAttributes), Inherit = 1 };
            nul = CreateFileW("NUL", 0x80000000, 3, &inherit, 3, 0, 0); // empty standard input, so nothing waits for typing
            var pipe = _output.ClientSafePipeHandle.DangerousGetHandle();

            // Pass on exactly these handles; otherwise two jobs starting together would hold each other's output open.
            var handles = stackalloc IntPtr[2] { nul, pipe };
            var jobs = stackalloc IntPtr[1] { _job };
            nint size = 0;
            InitializeProcThreadAttributeList(0, 2, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref size) ||
                !UpdateProcThreadAttribute(attributes, 0, 0x20002, handles, 2 * sizeof(IntPtr), 0, 0) ||
                !UpdateProcThreadAttribute(attributes, 0, 0x2000D, jobs, sizeof(IntPtr), 0, 0)) throw new Win32Exception();

            var startup = new StartupInfoEx
            {
                Size = sizeof(StartupInfoEx), Flags = 0x100, StdInput = nul, StdOutput = pipe, StdError = pipe, Attributes = attributes
            };
            var command = new StringBuilder(commandLine, commandLine.Length + 1);
            fixed (char* env = EnvironmentBlock(environment))
            {
                // extended startup info, unicode environment, no console window
                if (!CreateProcessW(null, command, 0, 0, true, 0x80000 | 0x400 | 0x08000000, env,
                        string.IsNullOrWhiteSpace(workingDir) ? null : workingDir, ref startup, out var info)) throw new Win32Exception();
                ProcessSampler.CloseHandle(info.Thread);
                _process = info.Process;
                Pid = info.Pid;
            }
        }
        catch
        {
            _output.Dispose();
            ProcessSampler.CloseHandle(_job);
            throw;
        }
        finally
        {
            if (attributes != 0) { DeleteProcThreadAttributeList(attributes); Marshal.FreeHGlobal(attributes); }
            if (nul != INVALID) ProcessSampler.CloseHandle(nul);
        }
        _output.DisposeLocalCopyOfClientHandle();
    }

    static string EnvironmentBlock(IReadOnlyDictionary<string, string>? extra)
    {
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry e in Environment.GetEnvironmentVariables()) all[(string)e.Key] = (string?)e.Value ?? "";
        foreach (var (key, value) in extra ?? new Dictionary<string, string>()) all[key] = value;
        var sb = new StringBuilder();
        foreach (var (key, value) in all) sb.Append(key).Append('=').Append(value.Replace('\0', ' ')).Append('\0');
        return sb.Append('\0').ToString();
    }

    public bool WaitForExit(int milliseconds) => WaitForSingleObject(_process, (uint)milliseconds) == 0;

    public int ExitCode => GetExitCodeProcess(_process, out var code) ? (int)code : -1;

    public void Kill() { lock (_lock) if (!_disposed) TerminateJobObject(_job, 1); }

    public void SetSuspended(bool suspend)
    {
        // Twice, to catch a process that was being started during the first pass.
        var done = new HashSet<int>();
        for (var pass = 0; pass < 2; pass++)
            foreach (var pid in Pids().Where(done.Add))
            {
                var handle = ProcessSampler.OpenProcess(0x800, false, pid);
                if (handle == 0) continue;
                _ = suspend ? ProcessSampler.NtSuspendProcess(handle) : ProcessSampler.NtResumeProcess(handle);
                ProcessSampler.CloseHandle(handle);
            }
    }

    /// <summary>Every process currently running as part of this job.</summary>
    public int[] Pids()
    {
        lock (_lock)
        {
            if (_disposed) return [];
            const int max = 2048;
            var buffer = new byte[8 + max * 8];
            fixed (byte* p = buffer)
            {
                if (!QueryInformationJobObject(_job, 3, p, (uint)buffer.Length, 0)) return [];
                var count = Math.Min(*(int*)(p + 4), max);
                var pids = new int[count];
                for (var i = 0; i < count; i++) pids[i] = (int)*(long*)(p + 8 + i * 8);
                return pids;
            }
        }
    }

    /// <summary>Totals for the whole tree, including children that have already ended.</summary>
    public (double CpuSeconds, ulong PeakReserved) Usage()
    {
        lock (_lock)
        {
            if (_disposed) return default;
            var accounting = stackalloc long[6];
            var limits = new ExtendedLimits();
            QueryInformationJobObject(_job, 1, accounting, 48, 0);
            QueryInformationJobObject(_job, 9, &limits, (uint)sizeof(ExtendedLimits), 0);
            return ((accounting[0] + accounting[1]) / 1e7, limits.PeakJobMemory);
        }
    }

    /// <summary>Memory the whole tree has reserved right now, in bytes. Programs often reserve far more than they use.</summary>
    public ulong Reserved()
    {
        lock (_lock)
        {
            if (_disposed) return 0;
            var usage = stackalloc ulong[2]; // now, and at most
            return QueryInformationJobObject(_job, 28, usage, 16, 0) ? usage[0] : 0;
        }
    }

    /// <summary>Physical memory the whole tree uses right now, in bytes.</summary>
    public ulong InUse() => ProcessSampler.MemoryInUse(Pids());

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ProcessSampler.CloseHandle(_job); // ends anything still running
            ProcessSampler.CloseHandle(_process);
        }
        _output.Dispose();
    }

    static readonly IntPtr INVALID = -1;

    [StructLayout(LayoutKind.Sequential)] struct SecurityAttributes { public int Length; public nint Descriptor; public int Inherit; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public IntPtr Process, Thread; public int Pid, Tid; }

    [StructLayout(LayoutKind.Sequential)]
    struct StartupInfoEx
    {
        public int Size; public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short ShowWindow, Reserved2; public nint Reserved3;
        public IntPtr StdInput, StdOutput, StdError, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public long PerProcessUserTime, PerJobUserTime; public uint LimitFlags; public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit; public nuint Affinity; public uint PriorityClass, SchedulingClass;
        public ulong Io0, Io1, Io2, Io3, Io4, Io5;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObjectW(nint security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int infoClass, void* info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr job, int infoClass, void* info, uint size, nint returned);
    [DllImport("kernel32.dll")] static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nint attribute, void* value, nint size, nint previous, nint returned);
    [DllImport("kernel32.dll")] static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string? app, StringBuilder command, nint processSecurity, nint threadSecurity, bool inherit, uint flags, char* environment, string? directory, ref StartupInfoEx startup, out ProcessInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, SecurityAttributes* security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr process, out uint code);
}
