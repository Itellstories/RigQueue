using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace TaskDeck;

/// <summary>A page that is refreshed only while it is on screen.</summary>
public interface IPage { void Refresh(); }

public abstract class Vm : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public static class Format
{
    public static string Bytes(double b) => b switch
    {
        >= 1L << 40 => $"{b / (1L << 40):0.0} TB", >= 1 << 30 => $"{b / (1 << 30):0.0} GB", >= 1 << 20 => $"{b / (1 << 20):0} MB",
        >= 1024 => $"{b / 1024:0} KB", _ => $"{b:0} B"
    };
    public static string Rate(double b) => b < 52 ? "0 KB/s" : b < 100 * 1024 ? $"{b / 1024:0.0} KB/s" : b < 1 << 30 ? $"{b / (1 << 20):0.0} MB/s" : $"{b / (1 << 30):0.0} GB/s";
    public static string Bits(double bytes)
    {
        var bits = bytes * 8;
        return bits < 1e6 ? $"{bits / 1e3:0} Kbps" : bits < 1e9 ? $"{bits / 1e6:0.0} Mbps" : $"{bits / 1e9:0.0} Gbps";
    }
    public static string Percent(double p) => p is >= 0.05 and < 9.95 ? $"{p:0.0}%" : $"{p:0}%";
    public static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    public static string Uptime(TimeSpan t) => t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{t.Minutes} min";
}

public static class Lists
{
    /// <summary>Makes the shown list match the wanted one with as few changes as possible, so selection and scrolling survive.</summary>
    public static void Sync<T>(this ObservableCollection<T> shown, IReadOnlyList<T> wanted) where T : class
    {
        var keep = new HashSet<T>(wanted, ReferenceEqualityComparer.Instance);
        for (var i = shown.Count - 1; i >= 0; i--) if (!keep.Contains(shown[i])) shown.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < shown.Count && ReferenceEquals(shown[i], wanted[i])) continue;
            var at = -1;
            for (var k = i + 1; k < shown.Count; k++) if (ReferenceEquals(shown[k], wanted[i])) { at = k; break; }
            if (at >= 0) shown.Move(at, i); else shown.Insert(i, wanted[i]);
        }
    }
}
