using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace RigQueue.Core.Monitoring;

public sealed record DiskSample(string Id, string Label, string Model, double Active, double ReadBps, double WriteBps, double ResponseMs);
public sealed record NetSample(string Id, string Name, string Adapter, double SendBps, double ReceiveBps, long LinkBps, string Address);
public sealed record GpuSample(string Id, string Name, double Usage, ulong MemUsed, ulong MemTotal, ulong SharedUsed,
    int? Temperature, double? Watts, IReadOnlyList<(string Engine, double Usage)> Engines);

public sealed record SystemSample
{
    public DateTime Time { get; init; }
    public double Cpu { get; init; }
    public double[] Cores { get; init; } = [];
    public double CpuGhz { get; init; }
    public ulong MemTotal { get; init; }
    public ulong MemAvailable { get; init; }
    public ulong MemUsed => MemTotal - MemAvailable;
    public double MemPercent => MemTotal == 0 ? 0 : 100.0 * MemUsed / MemTotal;
    public ulong Committed { get; init; }
    public ulong CommitLimit { get; init; }
    public ulong Cached { get; init; }
    public ulong PagedPool { get; init; }
    public ulong NonPagedPool { get; init; }

    // What the memory in use is made of. The four parts add up to MemUsed.
    /// <summary>Memory each process has to itself, added up: the same figures as the process list.</summary>
    public ulong ProgramMemory { get; init; }
    /// <summary>The parts of the Windows kernel and its drivers that are in memory now.</summary>
    public ulong WindowsMemory { get; init; }
    /// <summary>Files Windows is working with, and changes waiting to be written to disk.</summary>
    public ulong FileMemory { get; init; }
    /// <summary>The rest. Windows has no total for memory that programs share or that drivers lock.</summary>
    public ulong OtherMemory => MemUsed - Math.Min(MemUsed, ProgramMemory + WindowsMemory + FileMemory);
    public int Processes { get; init; }
    public int Threads { get; init; }
    public int Handles { get; init; }
    public TimeSpan Uptime { get; init; }
    public IReadOnlyList<DiskSample> Disks { get; init; } = [];
    public IReadOnlyList<NetSample> Networks { get; init; } = [];
    public IReadOnlyList<GpuSample> Gpus { get; init; } = [];

    public double DiskPeak => Disks.Count == 0 ? 0 : Disks.Max(d => d.Active);
    public double GpuPeak => Gpus.Count == 0 ? 0 : Gpus.Max(g => g.Usage);
    public double NetBps => Networks.Sum(n => n.SendBps + n.ReceiveBps);
}

public sealed record CpuInfo(string Name, int Cores, int Threads, double BaseGhz);

public sealed partial class SystemSampler : IDisposable
{
    readonly PdhQuery _pdh = new();
    readonly IntPtr _cpu, _freq, _perf, _idle, _read, _write, _latency, _gpu, _gpuMem, _gpuShared, _gpuProcMem;
    readonly IntPtr[] _windowsMem, _fileMem;
    readonly List<GpuAdapter> _adapters = GpuAdapters.List();
    readonly Nvml _nvml = new();
    readonly Dictionary<string, (long Sent, long Received, DateTime At)> _netLast = [];
    readonly Dictionary<string, string> _diskModels = [];

    public CpuInfo Cpu { get; } = ReadCpuInfo();

    /// <summary>GPU use and dedicated memory per process id, from the latest sample.</summary>
    internal Dictionary<int, (double Usage, ulong Memory)> GpuByProcess { get; private set; } = [];

    public SystemSampler()
    {
        _cpu = _pdh.Add(@"\Processor Information(*)\% Processor Utility");
        _freq = _pdh.Add(@"\Processor Information(_Total)\Processor Frequency");
        _perf = _pdh.Add(@"\Processor Information(_Total)\% Processor Performance");
        _idle = _pdh.Add(@"\PhysicalDisk(*)\% Idle Time");
        _read = _pdh.Add(@"\PhysicalDisk(*)\Disk Read Bytes/sec");
        _write = _pdh.Add(@"\PhysicalDisk(*)\Disk Write Bytes/sec");
        _latency = _pdh.Add(@"\PhysicalDisk(*)\Avg. Disk sec/Transfer");
        _gpu = _pdh.Add(@"\GPU Engine(*)\Utilization Percentage");
        _gpuMem = _pdh.Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
        _gpuShared = _pdh.Add(@"\GPU Adapter Memory(*)\Shared Usage");
        _gpuProcMem = _pdh.Add(@"\GPU Process Memory(*)\Dedicated Usage");
        // Pool Paged Bytes would count parts that were moved to disk, so this uses the resident figures.
        _windowsMem = [_pdh.Add(@"\Memory\Pool Nonpaged Bytes"), _pdh.Add(@"\Memory\Pool Paged Resident Bytes"), _pdh.Add(@"\Memory\System Code Resident Bytes"), _pdh.Add(@"\Memory\System Driver Resident Bytes")];
        _fileMem = [_pdh.Add(@"\Memory\System Cache Resident Bytes"), _pdh.Add(@"\Memory\Modified Page List Bytes")];
        _pdh.Collect(); // rates need two readings
    }

    public SystemSample Sample()
    {
        _pdh.Collect();
        double total = 0;
        var cores = new List<(int Group, int Index, double Value)>();
        foreach (var (name, value) in _pdh.Read(_cpu))
        {
            if (name == "_Total") total = Math.Clamp(value, 0, 100);
            else if (name.Split(',') is [var g, var i] && int.TryParse(g, out var gi) && int.TryParse(i, out var ii))
                cores.Add((gi, ii, Math.Clamp(value, 0, 100)));
        }

        var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        GlobalMemoryStatusEx(ref mem);
        var pi = new PerformanceInformation { Size = (uint)Marshal.SizeOf<PerformanceInformation>() };
        GetPerformanceInfo(ref pi, pi.Size);
        var page = (ulong)pi.PageSize;

        return new SystemSample
        {
            Time = DateTime.Now,
            Cpu = total,
            Cores = cores.OrderBy(c => c.Group).ThenBy(c => c.Index).Select(c => c.Value).ToArray(),
            CpuGhz = _pdh.ReadOne(_freq) * _pdh.ReadOne(_perf) / 100_000,
            MemTotal = mem.TotalPhys,
            MemAvailable = mem.AvailPhys,
            Committed = pi.CommitTotal * page,
            CommitLimit = pi.CommitLimit * page,
            Cached = pi.SystemCache * page,
            PagedPool = pi.KernelPaged * page,
            NonPagedPool = pi.KernelNonpaged * page,
            WindowsMemory = (ulong)_windowsMem.Sum(_pdh.ReadOne),
            FileMemory = (ulong)_fileMem.Sum(_pdh.ReadOne),
            Processes = (int)pi.ProcessCount,
            Threads = (int)pi.ThreadCount,
            Handles = (int)pi.HandleCount,
            Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64),
            Disks = ReadDisks(),
            Networks = ReadNetworks(),
            Gpus = ReadGpus()
        };
    }

    List<DiskSample> ReadDisks()
    {
        var read = _pdh.Read(_read).ToDictionary(x => x.Name, x => x.Value);
        var write = _pdh.Read(_write).ToDictionary(x => x.Name, x => x.Value);
        var latency = _pdh.Read(_latency).ToDictionary(x => x.Name, x => x.Value);
        var disks = new List<DiskSample>();
        foreach (var (name, idle) in _pdh.Read(_idle))
        {
            if (name == "_Total") continue;
            var parts = name.Split(' ', 2); // "0 C: D:"
            if (!_diskModels.TryGetValue(name, out var model))
                _diskModels[name] = model = int.TryParse(parts[0], out var n) ? ReadDiskModel(n) : "";
            var letters = parts.Length > 1 ? $" ({parts[1]})" : "";
            disks.Add(new DiskSample(name, $"Disk {parts[0]}{letters}", model, Math.Clamp(100 - idle, 0, 100),
                read.GetValueOrDefault(name), write.GetValueOrDefault(name), latency.GetValueOrDefault(name) * 1000));
        }
        return disks.OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
    }

    List<NetSample> ReadNetworks()
    {
        var list = new List<NetSample>();
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return list; }
        foreach (var nic in all)
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            try
            {
                var props = nic.GetIPProperties();
                // Filter drivers show up as copies of the real adapter; only adapters with an address are useful.
                var address = props.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;
                if (address is null) continue;
                var stats = nic.GetIPStatistics();
                var now = DateTime.UtcNow;
                double up = 0, down = 0;
                if (_netLast.TryGetValue(nic.Id, out var last) && (now - last.At).TotalSeconds is > 0.05 and var dt)
                {
                    up = Math.Max(0, stats.BytesSent - last.Sent) / dt;
                    down = Math.Max(0, stats.BytesReceived - last.Received) / dt;
                }
                _netLast[nic.Id] = (stats.BytesSent, stats.BytesReceived, now);
                list.Add(new NetSample(nic.Id, nic.Name, nic.Description, up, down, nic.Speed, address.ToString()));
            }
            catch (NetworkInformationException) { } // adapter vanished mid-read
        }
        return list;
    }

    List<GpuSample> ReadGpus()
    {
        var engines = new Dictionary<(string Luid, string Engine, string Type), double>();
        var processes = new Dictionary<int, (double Usage, ulong Memory)>();
        var perProcessEngine = new Dictionary<(int Pid, string Engine), double>();
        foreach (var (name, value) in _pdh.Read(_gpu))
        {
            var m = EngineName().Match(name);
            if (!m.Success) continue;
            var key = (m.Groups[2].Value.ToLowerInvariant(), m.Groups[3].Value, m.Groups[4].Value);
            engines[key] = engines.GetValueOrDefault(key) + value;
            var pk = (int.Parse(m.Groups[1].Value), m.Groups[2].Value + m.Groups[3].Value);
            perProcessEngine[pk] = perProcessEngine.GetValueOrDefault(pk) + value;
        }
        // Like Task Manager, a process or adapter is as busy as its busiest engine.
        foreach (var ((pid, _), value) in perProcessEngine)
            processes[pid] = (Math.Max(processes.GetValueOrDefault(pid).Usage, Math.Min(value, 100)), 0);
        foreach (var (name, value) in _pdh.Read(_gpuProcMem))
        {
            var m = ProcessMemoryName().Match(name);
            if (!m.Success) continue;
            var pid = int.Parse(m.Groups[1].Value);
            var old = processes.GetValueOrDefault(pid);
            processes[pid] = (old.Usage, old.Memory + (ulong)Math.Max(0, value));
        }
        GpuByProcess = processes;

        var dedicated = _pdh.Read(_gpuMem);
        var shared = _pdh.Read(_gpuShared);
        static ulong SumFor(List<(string Name, double Value)> items, string luid) =>
            (ulong)items.Where(x => x.Name.StartsWith(luid, StringComparison.OrdinalIgnoreCase)).Sum(x => Math.Max(0, x.Value));

        var result = new List<GpuSample>();
        uint nvidia = 0;
        for (var i = 0; i < _adapters.Count; i++)
        {
            var a = _adapters[i];
            var byType = engines.Where(e => e.Key.Luid == a.LuidKey)
                .GroupBy(e => e.Key.Type)
                .Select(g => (Engine: g.Key, Usage: Math.Clamp(g.Max(x => x.Value), 0, 100)))
                .OrderByDescending(x => x.Usage).ToList();
            var (temp, watts) = a.IsNvidia ? _nvml.Read(nvidia++) : (null, null);
            result.Add(new GpuSample(a.LuidKey, a.Name, byType.Count == 0 ? 0 : byType[0].Usage, SumFor(dedicated, a.LuidKey),
                a.DedicatedMemory, SumFor(shared, a.LuidKey), temp, watts, byType));
        }
        return result;
    }

    [GeneratedRegex(@"^pid_(\d+)_(luid_0x[0-9A-Fa-f]+_0x[0-9A-Fa-f]+)_phys_\d+_eng_(\d+)_engtype_(.*)$")]
    private static partial Regex EngineName();
    [GeneratedRegex(@"^pid_(\d+)_luid_")]
    private static partial Regex ProcessMemoryName();

    static CpuInfo ReadCpuInfo()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        var name = (key?.GetValue("ProcessorNameString") as string ?? "Processor").Trim();
        var mhz = key?.GetValue("~MHz") is int m ? m : 0;
        return new CpuInfo(name, CountPhysicalCores(), Environment.ProcessorCount, mhz / 1000.0);
    }

    static unsafe int CountPhysicalCores()
    {
        uint size = 0;
        GetLogicalProcessorInformationEx(0, null, ref size); // 0 = RelationProcessorCore
        if (size == 0) return Environment.ProcessorCount;
        var buffer = new byte[size];
        fixed (byte* p = buffer)
        {
            if (!GetLogicalProcessorInformationEx(0, p, ref size)) return Environment.ProcessorCount;
            var count = 0;
            for (uint offset = 0; offset < size; offset += *(uint*)(p + offset + 4)) count++;
            return count;
        }
    }

    static unsafe string ReadDiskModel(int number)
    {
        // Zero desired access: enough for a property query, and needs no administrator rights.
        using var handle = CreateFileW($@"\\.\PhysicalDrive{number}", 0, 3, 0, 3, 0, 0);
        if (handle.IsInvalid) return "";
        var query = stackalloc byte[12];
        new Span<byte>(query, 12).Clear(); // StorageDeviceProperty, PropertyStandardQuery
        var buffer = new byte[1024];
        fixed (byte* p = buffer)
        {
            if (!DeviceIoControl(handle, 0x2D1400, query, 12, p, (uint)buffer.Length, out var got, 0) || got < 24) return "";
            string At(int field)
            {
                var offset = BitConverter.ToInt32(buffer, field);
                if (offset <= 0 || offset >= got) return "";
                var end = Array.IndexOf(buffer, (byte)0, offset);
                return Encoding.ASCII.GetString(buffer, offset, Math.Max(0, end - offset)).Trim();
            }
            return $"{At(12)} {At(16)}".Trim();
        }
    }

    public void Dispose() => _pdh.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);
    [DllImport("psapi.dll")] static extern bool GetPerformanceInfo(ref PerformanceInformation info, uint size);
    [DllImport("kernel32.dll")] static extern unsafe bool GetLogicalProcessorInformationEx(int relation, byte* buffer, ref uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll")]
    static extern unsafe bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, byte* input, uint inputSize, byte* output, uint outputSize, out uint returned, nint overlapped);
}
