using System.Runtime.InteropServices;

namespace RigQueue.Core.Monitoring;

/// <summary>Thin wrapper over Windows performance counters (the same source Task Manager uses for most graphs).</summary>
internal sealed class PdhQuery : IDisposable
{
    const uint FmtDouble = 0x200, FmtNoCap100 = 0x8000, MoreData = 0x800007D2;
    IntPtr _query;

    public PdhQuery()
    {
        if (PdhOpenQueryW(null, 0, out _query) != 0) _query = 0;
    }

    /// <summary>Returns 0 when the counter does not exist on this PC; reads of handle 0 return nothing.</summary>
    public IntPtr Add(string path) =>
        _query != 0 && PdhAddEnglishCounterW(_query, path, 0, out var c) == 0 ? c : 0;

    public void Collect() { if (_query != 0) PdhCollectQueryData(_query); }

    public unsafe List<(string Name, double Value)> Read(IntPtr counter)
    {
        var result = new List<(string, double)>();
        if (counter == 0) return result;
        uint size = 0, count = 0;
        if (PdhGetFormattedCounterArrayW(counter, FmtDouble | FmtNoCap100, ref size, ref count, null) != MoreData) return result;
        size += 4096; // instances can appear between the two calls
        var buffer = new byte[size];
        fixed (byte* p = buffer)
        {
            if (PdhGetFormattedCounterArrayW(counter, FmtDouble | FmtNoCap100, ref size, ref count, p) != 0) return result;
            // PDH_FMT_COUNTERVALUE_ITEM_W on x64: name pointer, status, padding, double
            for (var i = 0; i < count; i++)
            {
                var item = p + i * 24;
                if (*(uint*)(item + 8) > 1) continue; // not PDH_CSTATUS_VALID_DATA / NEW_DATA
                var value = *(double*)(item + 16);
                result.Add((new string(*(char**)item), double.IsFinite(value) ? value : 0));
            }
        }
        return result;
    }

    public double ReadOne(IntPtr counter)
    {
        var all = Read(counter);
        return all.Count > 0 ? all[0].Value : 0;
    }

    public void Dispose()
    {
        if (_query != 0) PdhCloseQuery(_query);
        _query = 0;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? source, nint user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, nint user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern unsafe uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, ref uint count, byte* buffer);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
}
