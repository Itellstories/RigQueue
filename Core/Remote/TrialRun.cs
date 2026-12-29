using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace RigQueue.Core.Remote;

/// <summary>
/// Some antivirus programs, such as Norton, hold a program they haven't seen before, run a copy of it to see what it does, and
/// then let the original go on. The copy does its work for real, so the first "rigq add" after an update would add its job twice.
/// The second request gives itself away: same parent and same words, from a process older than the one that has already been and gone.
/// </summary>
public sealed class TrialRun
{
    sealed record Request(DateTime At, string Words, int Pid, int Parent, long Started, JsonObject Answer);

    static readonly TimeSpan Longest = TimeSpan.FromMinutes(2);
    readonly List<Request> _recent = [];

    /// <summary>What a command-line run says about itself.</summary>
    public static JsonObject Me()
    {
        using var me = Process.GetCurrentProcess();
        return new JsonObject { ["pid"] = me.Id, ["parent"] = Parent(me), ["started"] = me.StartTime.ToUniversalTime().Ticks };
    }

    /// <summary>Does the work, or gives the earlier answer when this is the original of a copy that has done it already.</summary>
    public JsonObject Once(string words, JsonObject? client, Func<JsonObject> work)
    {
        if (!int.TryParse(client?["pid"]?.ToString(), out var pid) || !int.TryParse(client?["parent"]?.ToString(), out var parent) || !long.TryParse(client?["started"]?.ToString(), out var started) || parent == 0) return work();
        lock (_recent)
        {
            _recent.RemoveAll(r => DateTime.UtcNow - r.At > Longest);
            if (_recent.Find(r => r.Words == words && r.Parent == parent && r.Started > started && !Running(r.Pid)) is { } copy)
            {
                _recent.Remove(copy);
                return (JsonObject)copy.Answer.DeepClone();
            }
        }
        var answer = work();
        lock (_recent) _recent.Add(new Request(DateTime.UtcNow, words, pid, parent, started, (JsonObject)answer.DeepClone()));
        return answer;
    }

    static bool Running(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    static int Parent(Process p)
    {
        var info = new long[6];
        return NtQueryInformationProcess(p.Handle, 0, info, info.Length * sizeof(long), out _) == 0 ? (int)info[5] : 0;
    }

    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr process, int kind, long[] info, int size, out int written);
}
