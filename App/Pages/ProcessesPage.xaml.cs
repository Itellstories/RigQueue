using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RigQueue.Core.Monitoring;
using RigQueue.Dialogs;

namespace RigQueue.Pages;

public sealed class ProcessRow(string key, bool child) : Vm
{
    public string Key { get; } = key;
    public List<ProcessSample> Processes { get; private set; } = [];
    public bool Expanded { get; set; }
    public bool IsGroup => Processes.Count > 1;

    // raw values, for sorting
    public int Pid { get; private set; }
    public double Cpu { get; private set; }
    public ulong Memory { get; private set; }
    public double Io { get; private set; }
    public double Gpu { get; private set; }
    public ulong GpuMemory { get; private set; }

    string _name = "", _tip = "", _job = "", _pid = "", _user = "", _cpu = "", _memory = "", _io = "", _gpu = "", _gpuMemory = "", _glyph = "";
    double _cpuHeat, _memoryHeat, _ioHeat, _gpuHeat;
    Visibility _expander = Visibility.Hidden;
    ImageSource? _icon;
    public Thickness Indent { get; } = new(child ? 30 : 4, 0, 6, 0);
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Tip { get => _tip; private set => Set(ref _tip, value); }
    public string Job { get => _job; private set => Set(ref _job, value); }
    public string PidText { get => _pid; private set => Set(ref _pid, value); }
    public string User { get => _user; private set => Set(ref _user, value); }
    public string CpuText { get => _cpu; private set => Set(ref _cpu, value); }
    public string MemoryText { get => _memory; private set => Set(ref _memory, value); }
    public string IoText { get => _io; private set => Set(ref _io, value); }
    public string GpuText { get => _gpu; private set => Set(ref _gpu, value); }
    public string GpuMemoryText { get => _gpuMemory; private set => Set(ref _gpuMemory, value); }
    public double CpuHeat { get => _cpuHeat; private set => Set(ref _cpuHeat, value); }
    public double MemoryHeat { get => _memoryHeat; private set => Set(ref _memoryHeat, value); }
    public double IoHeat { get => _ioHeat; private set => Set(ref _ioHeat, value); }
    public double GpuHeat { get => _gpuHeat; private set => Set(ref _gpuHeat, value); }
    public string ExpanderGlyph { get => _glyph; private set => Set(ref _glyph, value); }
    public Visibility ExpanderVisibility { get => _expander; private set => Set(ref _expander, value); }
    public ImageSource? Icon { get => _icon; private set => Set(ref _icon, value); }

    /// <summary>Five steps, so a cell doesn't flicker with every small change.</summary>
    static double Heat(double value, double full) => value <= 0 ? 0 : Math.Ceiling(Math.Clamp(Math.Sqrt(value / full), 0, 1) * 5) / 5 * 0.4;

    public void Update(List<ProcessSample> processes, Dictionary<int, string> jobs, Dictionary<int, string> services, ulong memTotal)
    {
        Processes = processes;
        var lead = processes.Find(p => p.IsApp) ?? processes[0];
        Pid = lead.Pid;
        (Cpu, Io, Gpu) = (processes.Sum(p => p.Cpu), processes.Sum(p => p.IoBps), Math.Min(100, processes.Sum(p => p.Gpu)));
        Memory = processes.Aggregate(0UL, (sum, p) => sum + p.Memory);
        GpuMemory = processes.Aggregate(0UL, (sum, p) => sum + p.GpuMemory);
        var suspended = processes.All(p => p.Suspended);
        Name = (child ? (lead.WindowTitle.Length > 0 ? lead.WindowTitle : lead.Name) : services.TryGetValue(lead.Pid, out var service) ? "Service host: " + service : lead.Description) + (IsGroup ? $" ({processes.Count})" : "") + (suspended ? ", suspended" : "");
        Tip = lead.Path.Length > 0 ? lead.Path : lead.Name;
        Job = processes.Select(p => jobs.GetValueOrDefault(p.Pid)).FirstOrDefault(j => j is not null) ?? "";
        PidText = IsGroup ? "" : Pid.ToString();
        User = lead.User;
        (CpuText, MemoryText, IoText) = (Cpu < 0.05 ? "0%" : $"{Cpu:0.0}%", Format.Bytes(Memory), Format.Rate(Io));
        (GpuText, GpuMemoryText) = (Gpu < 0.05 ? "0%" : $"{Gpu:0.0}%", GpuMemory == 0 ? "" : Format.Bytes(GpuMemory));
        (CpuHeat, MemoryHeat, IoHeat, GpuHeat) = (Cpu < 0.05 ? 0 : Heat(Cpu, 60), Heat(Memory, memTotal * 0.4), Io < 1024 ? 0 : Heat(Io, 100e6), Gpu < 0.05 ? 0 : Heat(Gpu, 80));
        ExpanderVisibility = IsGroup ? Visibility.Visible : Visibility.Hidden;
        ExpanderGlyph = Expanded ? "\uE70D" : "\uE76C";
        Icon ??= Icons.Get(lead.Path);
    }
}

public partial class ProcessesPage : UserControl, IPage
{
    readonly ObservableCollection<ProcessRow> _rows = [];
    readonly Dictionary<string, ProcessRow> _known = [];
    IReadOnlyList<ProcessSample>? _shown;
    Dictionary<int, string> _services = []; // what each svchost.exe is for
    DateTime _servicesRead, _suggested;
    string _sort = "Cpu";
    bool _descending = true;

    public ProcessesPage()
    {
        InitializeComponent();
        Table.ItemsSource = _rows;
        Table.Columns.First(c => c.SortMemberPath == "Cpu").SortDirection = ListSortDirection.Descending;
        Table.ContextMenu = new ContextMenu();
        SizeChanged += (_, _) => // a narrow window keeps the title and the buttons, and gives up room from the rest
        {
            Search.Width = Math.Clamp(ActualWidth - 520, 70, 210);
            Count.Visibility = ActualWidth < 860 ? Visibility.Collapsed : Visibility.Visible;
        };
        Table.ContextMenuOpening += (_, e) => { if (!BuildMenu(Table.ContextMenu)) e.Handled = true; };
    }

    void ViewChanged(object sender, RoutedEventArgs e) { _shown = null; if (IsLoaded) Refresh(); }

    public void Refresh()
    {
        var processes = App.Monitor.Processes;
        // Hold still while a menu is open, so the row under it stays the row it was opened for.
        if (ReferenceEquals(processes, _shown) || processes.Count == 0 || Table.ContextMenu?.IsOpen == true) return;
        _shown = processes;
        ReadServices(processes);
        CountSuggestions(processes);
        var jobs = App.Queue.JobByProcess();
        var memory = App.Monitor.Latest?.MemTotal ?? 1;
        var live = new HashSet<string>();

        ProcessRow Row(string key, bool child, List<ProcessSample> items)
        {
            if (!_known.TryGetValue(key, out var row)) _known[key] = row = new ProcessRow(key, child);
            row.Update(items, jobs, _services, memory);
            live.Add(key);
            return row;
        }

        var text = Search.Text.Trim();
        IEnumerable<ProcessSample> visible = processes;
        if (text.Length > 0)
            visible = processes.Where(p => p.Description.Contains(text, StringComparison.OrdinalIgnoreCase) || p.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || p.Pid.ToString() == text ||
                p.User.Contains(text, StringComparison.OrdinalIgnoreCase) || _services.GetValueOrDefault(p.Pid, "").Contains(text, StringComparison.OrdinalIgnoreCase) || jobs.GetValueOrDefault(p.Pid, "").Contains(text, StringComparison.OrdinalIgnoreCase));

        var wanted = new List<ProcessRow>();
        if (GroupBox.IsChecked == true)
        {
            // Service hosts share one program but have nothing to do with each other, so they stay separate.
            var groups = visible.GroupBy(p => p.Path.Length == 0 || p.Name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) ? $"p{p.Pid}:{p.CreateTime}" : "g" + p.Path.ToLowerInvariant())
                .Select(g => Row(g.Key, false, [.. g])).ToList();
            foreach (var g in Order(groups))
            {
                wanted.Add(g);
                if (g is { Expanded: true, IsGroup: true }) wanted.AddRange(Order(g.Processes.Select(p => Row($"c{p.Pid}:{p.CreateTime}", true, [p]))));
            }
        }
        else wanted.AddRange(Order(visible.Select(p => Row($"p{p.Pid}:{p.CreateTime}", false, [p]))));

        foreach (var key in _known.Keys.Where(k => !live.Contains(k)).ToList()) _known.Remove(key);
        _rows.Sync(wanted);
        Count.Text = text.Length > 0 ? $"{visible.Count()} of {processes.Count}" : $"{processes.Count} running, {processes.Count(p => p.IsApp)} with a window";
    }

    async void CountSuggestions(IReadOnlyList<ProcessSample> processes)
    {
        if (DateTime.UtcNow - _suggested < TimeSpan.FromSeconds(10)) return;
        _suggested = DateTime.UtcNow;
        var jobs = App.Queue.JobByProcess();
        var count = await Task.Run(() => EndSuggestions.Find(processes, jobs).Count);
        SuggestButton.Content = count == 0 ? "Suggestions" : $"Suggestions ({count})";
    }

    void Suggest(object sender, RoutedEventArgs e)
    {
        new SuggestionsDialog(EndSuggestions.Find(App.Monitor.Processes, App.Queue.JobByProcess())) { Owner = Window.GetWindow(this) }.ShowDialog();
        _suggested = default;
    }

    async void ReadServices(IReadOnlyList<ProcessSample> processes)
    {
        if (DateTime.UtcNow - _servicesRead < TimeSpan.FromSeconds(15)) return;
        _servicesRead = DateTime.UtcNow;
        try
        {
            var hosts = processes.Where(p => p.Name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase)).Select(p => p.Pid).ToHashSet();
            _services = await Task.Run(() => WindowsServices.List().Where(s => hosts.Contains(s.Pid)).GroupBy(s => s.Pid)
                .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.First().DisplayName : $"{g.First().DisplayName} and {g.Count() - 1} more"));
        }
        catch (Win32Exception) { } // names are a convenience; the plain ones still show
    }

    IEnumerable<ProcessRow> Order(IEnumerable<ProcessRow> rows)
    {
        IOrderedEnumerable<ProcessRow> By<T>(Func<ProcessRow, T> key, IComparer<T>? comparer = null) => _descending ? rows.OrderByDescending(key, comparer) : rows.OrderBy(key, comparer);
        var ordered = _sort switch
        {
            "Cpu" => By(r => Math.Round(r.Cpu, 1)), "Memory" => By(r => r.Memory), "Io" => By(r => r.Io), "Gpu" => By(r => Math.Round(r.Gpu, 1)), "GpuMemory" => By(r => r.GpuMemory),
            "Pid" => By(r => r.Pid), "User" => By(r => r.User, StringComparer.CurrentCultureIgnoreCase), "Job" => By(r => r.Job, StringComparer.CurrentCultureIgnoreCase), _ => By(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
        };
        return _sort is "Cpu" or "Gpu" or "Io" ? ordered.ThenByDescending(r => r.Memory) : ordered; // idle rows keep a steady order
    }

    void Sort(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var text = e.Column.SortMemberPath is "Name" or "User" or "Pid";
        _descending = _sort == e.Column.SortMemberPath ? !_descending : !text;
        _sort = e.Column.SortMemberPath;
        foreach (var c in Table.Columns) c.SortDirection = null;
        e.Column.SortDirection = _descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        _shown = null;
        Refresh();
    }

    void Expand(object sender, RoutedEventArgs e) => Toggle((ProcessRow)((Button)sender).DataContext);
    void Toggle(ProcessRow row) { row.Expanded = !row.Expanded; _shown = null; Refresh(); }
    void SelectionMoved(object sender, SelectionChangedEventArgs e) => EndButton.IsEnabled = Table.SelectedItem is not null;

    void TableKey(object sender, KeyEventArgs e)
    {
        if (Table.SelectedItem is not ProcessRow row) return;
        if (e.Key == Key.Delete) { e.Handled = true; End([.. row.Processes], row.Name); }
        else if (row.IsGroup && (e.Key == Key.Right && !row.Expanded || e.Key == Key.Left && row.Expanded)) { e.Handled = true; Toggle(row); }
    }

    // ---- actions ----

    bool BuildMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (Table.SelectedItem is not ProcessRow row) return false;
        var targets = row.Processes.ToList(); // fixed now: the row keeps changing while the menu is open
        var name = row.Name;
        MenuItem Add(ItemsControl parent, string label, Action action)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => action();
            parent.Items.Add(item);
            return item;
        }
        Add(menu, "End task", () => End(targets, name));
        Add(menu, "End task and everything it started", () => End(WithChildren(targets), name + " and everything it started"));
        menu.Items.Add(new Separator());
        var suspended = targets.All(p => p.Suspended);
        Add(menu, suspended ? "Resume" : "Suspend", () => App.Try($"{(suspended ? "resume" : "suspend")} {name}", () => { foreach (var p in targets) ProcessSampler.SetSuspended(p, !suspended); }));
        var priority = new MenuItem { Header = "Priority" };
        foreach (var (label, value) in new[] { ("High", ProcessPriorityClass.High), ("Above normal", ProcessPriorityClass.AboveNormal), ("Normal", ProcessPriorityClass.Normal), ("Below normal", ProcessPriorityClass.BelowNormal), ("Low", ProcessPriorityClass.Idle) })
            Add(priority, label, () => App.Try($"change the priority of {name}", () => { foreach (var p in targets) ProcessSampler.SetPriority(p, value); }));
        menu.Items.Add(priority);
        if (targets[0].Path is { Length: > 0 } path)
        {
            menu.Items.Add(new Separator());
            Add(menu, "Open file location", () => Process.Start("explorer.exe", $"/select,\"{path}\""));
            Add(menu, "Copy path", () => Clipboard.SetText(path));
        }
        return true;
    }

    static List<ProcessSample> WithChildren(List<ProcessSample> roots)
    {
        var all = App.Monitor.Processes;
        var found = roots.ToDictionary(p => p.Key);
        var pending = new Queue<ProcessSample>(roots);
        while (pending.TryDequeue(out var parent))
            foreach (var p in all.Where(p => p.ParentPid == parent.Pid && p.CreateTime >= parent.CreateTime)) // a reused parent id is newer than its supposed child
                if (found.TryAdd(p.Key, p)) pending.Enqueue(p);
        return [.. found.Values];
    }

    void EndTask(object sender, RoutedEventArgs e) { if (Table.SelectedItem is ProcessRow row) End([.. row.Processes], row.Name); }

    static void End(List<ProcessSample> targets, string name)
    {
        if (targets.Any(p => p.Pid == Environment.ProcessId)) { App.Tell("That's RigQueue itself. Close its window instead."); return; }
        if (!App.Ask($"End {name}?{(targets.Count > 1 && !name.Contains('(') ? $" That's {targets.Count} processes." : "")} Unsaved work in it will be lost.")) return;
        App.Try($"end {name}", () => EndAll(targets));
    }

    internal static void EndAll(List<ProcessSample> targets)
    {
        Exception? first = null;
        var alive = App.Monitor.Processes.Select(p => p.Key).ToHashSet();
        foreach (var p in targets)
            try { ProcessSampler.End(p); }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException)
            {
                if (e is not Win32Exception { NativeErrorCode: 87 } && alive.Contains(p.Key)) first ??= e; // 87: it ended along with its parent
            }
        if (first is not null) throw first;
    }
}

/// <summary>Program icons, loaded once per file.</summary>
static class Icons
{
    static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? Get(string path)
    {
        if (path.Length == 0) return null;
        return Cache.GetOrAdd(path, static p =>
        {
            if (SHGetFileInfoW(p, 0, out var info, Marshal.SizeOf<FileInfoW>(), 0x101) == 0 || info.Icon == 0) return null; // icon, small
            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            catch (COMException) { return null; }
            finally { DestroyIcon(info.Icon); }
        });
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct FileInfoW
    {
        public IntPtr Icon; public int Index; public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern nint SHGetFileInfoW(string path, uint attributes, out FileInfoW info, int size, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
}
