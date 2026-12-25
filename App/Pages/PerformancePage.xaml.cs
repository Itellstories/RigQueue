using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using RigQueue.Controls;
using RigQueue.Core.Monitoring;

namespace RigQueue.Pages;

public sealed class ResourceVm(string kind, string id) : Vm
{
    public string Kind { get; } = kind;
    public string Id { get; } = id;
    public LineChart Spark { get; } = new() { Compact = true };
    string _title = "", _summary = "";
    public string Title { get => _title; set => Set(ref _title, value); }
    public string Summary { get => _summary; set => Set(ref _summary, value); }
}

public partial class PerformancePage : UserControl, IPage
{
    sealed record MemoryPart(string Name, ulong Bytes, string Brush, string Tip)
    {
        public string Text => Format.Bytes(Bytes);
        public System.Windows.Media.Brush Fill => Theme.Brush(Brush);
    }

    sealed record SpanChoice(string Label, TimeSpan Span) { public override string ToString() => Label; }

    readonly ObservableCollection<ResourceVm> _items = [];
    DateTime _shown;
    string? _select;

    public PerformancePage()
    {
        InitializeComponent();
        SpanBox.ItemsSource = new[] { new SpanChoice("1 minute", TimeSpan.FromMinutes(1)), new SpanChoice("5 minutes", TimeSpan.FromMinutes(5)), new SpanChoice("15 minutes", TimeSpan.FromMinutes(15)) };
        SpanBox.SelectedIndex = 0;
        Items.ItemsSource = _items;
    }

    public void Select(string kind)
    {
        if (_items.FirstOrDefault(i => i.Kind == kind) is { } item) Items.SelectedItem = item;
        else _select = kind;
    }

    void Changed(object sender, RoutedEventArgs e) { _shown = default; if (IsLoaded) Refresh(); }

    public void Refresh()
    {
        if (App.Monitor.Latest is not { } now || now.Time == _shown) return;
        _shown = now.Time;
        var span = ((SpanChoice)SpanBox.SelectedItem).Span;
        var history = App.Monitor.History(span);
        var times = history.Select(s => s.Time).ToList();

        // Devices can come and go, so the list is rebuilt from the latest reading each time.
        var wanted = new List<ResourceVm>();
        ResourceVm Item(string kind, string id, string title, string summary, double? max, Func<SystemSample, double> read)
        {
            var vm = _items.FirstOrDefault(i => i.Kind == kind && i.Id == id) ?? new ResourceVm(kind, id);
            (vm.Title, vm.Summary) = (title, summary);
            vm.Spark.Show(times, span, [new ChartSeries("", kind, history.Select(read).ToList())], max, _ => "");
            wanted.Add(vm);
            return vm;
        }
        Item("Cpu", "", "CPU", $"{Format.Percent(now.Cpu)} at {now.CpuGhz:0.00} GHz", 100, s => s.Cpu);
        Item("Memory", "", "Memory", $"{Format.Bytes(now.MemUsed)} of {Format.Bytes(now.MemTotal)}", 100, s => s.MemPercent);
        foreach (var d in now.Disks) Item("Disk", d.Id, d.Label, $"{Format.Percent(d.Active)} active", 100, s => s.Disks.FirstOrDefault(x => x.Id == d.Id)?.Active ?? 0);
        foreach (var n in now.Networks) Item("Network", n.Id, n.Name, $"{Format.Bits(n.SendBps)} up, {Format.Bits(n.ReceiveBps)} down", null, s => s.Networks.FirstOrDefault(x => x.Id == n.Id) is { } x ? x.SendBps + x.ReceiveBps : 0);
        foreach (var g in now.Gpus) Item("Gpu", g.Id, now.Gpus.Count > 1 ? g.Name : "GPU", Format.Percent(g.Usage) + (g.Temperature is { } t ? $" at {t} °C" : ""), 100, s => s.Gpus.FirstOrDefault(x => x.Id == g.Id)?.Usage ?? 0);
        _items.Sync(wanted);
        if (_select is not null) { Items.SelectedItem = _items.FirstOrDefault(i => i.Kind == _select); _select = null; }
        if (Items.SelectedItem is null) { Items.SelectedIndex = 0; return; } // selecting refreshes again

        ShowDetail((ResourceVm)Items.SelectedItem, now, history, times, span);
    }

    void ShowDetail(ResourceVm item, SystemSample now, List<SystemSample> history, List<DateTime> times, TimeSpan span)
    {
        var jobs = App.Queue.Spans();
        var facts = new List<KeyValuePair<string, string>>();
        void Fact(string name, string value) => facts.Add(new(name, value));
        void Graph(LineChart chart, double? max, Func<double, string> format, bool withJobs, params (string Name, string Brush, Func<SystemSample, double> Read)[] series) =>
            chart.Show(times, span, series.Select(s => new ChartSeries(s.Name, s.Brush, history.Select(s.Read).ToList())).ToList(), max, format, withJobs ? jobs : null);
        static string Pct(double v) => Format.Percent(v);

        var perCore = item.Kind == "Cpu" && CoresBox.IsChecked == true;
        string? second = null;
        Heading.Text = item.Title;
        switch (item.Kind)
        {
            case "Cpu":
                var cpu = App.Monitor.Cpu;
                Hardware.Text = cpu.Name;
                if (perCore) ShowCores(now, history, times, span);
                else Graph(Main, 100, Pct, true, ("Usage", "Cpu", s => s.Cpu));
                Fact("Usage", Pct(now.Cpu)); Fact("Speed", $"{now.CpuGhz:0.00} GHz"); Fact("Processes", $"{now.Processes:N0}"); Fact("Threads", $"{now.Threads:N0}");
                Fact("Handles", $"{now.Handles:N0}"); Fact("On for", Format.Uptime(now.Uptime)); Fact("Cores and threads", $"{cpu.Cores} and {cpu.Threads}"); Fact("Base speed", $"{cpu.BaseGhz:0.00} GHz");
                break;
            case "Memory":
                Hardware.Text = Format.Bytes(now.MemTotal);
                Graph(Main, now.MemTotal, v => Format.Bytes(v), true, ("In use", "Memory", s => s.MemUsed));
                Fact("In use", Format.Bytes(now.MemUsed)); Fact("Available", Format.Bytes(now.MemAvailable)); Fact("Committed", $"{Format.Bytes(now.Committed)} of {Format.Bytes(now.CommitLimit)}"); Fact("Cached", Format.Bytes(now.Cached));
                Fact("Paged pool", Format.Bytes(now.PagedPool)); Fact("Non-paged pool", Format.Bytes(now.NonPagedPool));
                ShowParts(now);
                break;
            case "Disk" when now.Disks.FirstOrDefault(d => d.Id == item.Id) is { } disk:
                DiskSample? D(SystemSample s) => s.Disks.FirstOrDefault(d => d.Id == item.Id);
                Hardware.Text = disk.Model;
                Graph(Main, 100, Pct, true, ("Active time", "Disk", s => D(s)?.Active ?? 0));
                second = "Transfer rate";
                Graph(Second, null, Format.Rate, false, ("Read", "Cpu", s => D(s)?.ReadBps ?? 0), ("Write", "Gpu", s => D(s)?.WriteBps ?? 0));
                Fact("Active time", Pct(disk.Active)); Fact("Read", Format.Rate(disk.ReadBps)); Fact("Write", Format.Rate(disk.WriteBps)); Fact("Average response", $"{disk.ResponseMs:0.0} ms");
                break;
            case "Network" when now.Networks.FirstOrDefault(n => n.Id == item.Id) is { } net:
                NetSample? N(SystemSample s) => s.Networks.FirstOrDefault(n => n.Id == item.Id);
                Hardware.Text = net.Adapter;
                Graph(Main, null, Format.Bits, true, ("Receive", "Network", s => N(s)?.ReceiveBps ?? 0), ("Send", "Second", s => N(s)?.SendBps ?? 0));
                Fact("Send", Format.Bits(net.SendBps)); Fact("Receive", Format.Bits(net.ReceiveBps)); Fact("Link speed", Format.Bits(net.LinkBps / 8.0)); Fact("IPv4 address", net.Address);
                break;
            case "Gpu" when now.Gpus.FirstOrDefault(g => g.Id == item.Id) is { } gpu:
                GpuSample? G(SystemSample s) => s.Gpus.FirstOrDefault(g => g.Id == item.Id);
                Hardware.Text = gpu.Name;
                Graph(Main, 100, Pct, true, ("Usage", "Gpu", s => G(s)?.Usage ?? 0));
                second = "Dedicated memory";
                Graph(Second, gpu.MemTotal, v => Format.Bytes(v), false, ("In use", "Gpu", s => G(s)?.MemUsed ?? 0));
                Fact("Usage", Pct(gpu.Usage)); Fact("Dedicated memory", $"{Format.Bytes(gpu.MemUsed)} of {Format.Bytes(gpu.MemTotal)}"); Fact("Shared memory", Format.Bytes(gpu.SharedUsed));
                if (gpu.Temperature is { } t) Fact("Temperature", $"{t} °C");
                if (gpu.Watts is { } w) Fact("Power", $"{w:0} W");
                foreach (var (engine, usage) in gpu.Engines.Where(e => e.Engine is "3D" or "Copy" or "Compute_0" or "VideoDecode" or "VideoEncode").OrderBy(e => e.Engine).Take(3))
                    Fact(engine switch { "Compute_0" => "Compute", "VideoDecode" => "Video decode", "VideoEncode" => "Video encode", _ => engine }, Pct(usage));
                break;
        }
        PartsPanel.Visibility = item.Kind == "Memory" ? Visibility.Visible : Visibility.Collapsed;
        CoresBox.Visibility = item.Kind == "Cpu" ? Visibility.Visible : Visibility.Collapsed;
        Main.Visibility = perCore ? Visibility.Collapsed : Visibility.Visible;
        Cores.Visibility = perCore ? Visibility.Visible : Visibility.Collapsed;
        SecondPanel.Visibility = second is null ? Visibility.Collapsed : Visibility.Visible;
        SecondRow.Height = second is null ? new GridLength(0) : new GridLength(0.6, GridUnitType.Star);
        SecondTitle.Text = second ?? "";
        Facts.ItemsSource = facts;
    }

    void ShowParts(SystemSample now)
    {
        MemoryPart[] parts =
        [
            new("Programs", now.ProgramMemory, "Memory", "Memory each program has to itself. It is the Memory column on the Processes page, added up."),
            new("Windows and drivers", now.WindowsMemory, "MemoryDeep", "Memory the core of Windows and its drivers use for themselves."),
            new("Files", now.FileMemory, "MemoryPale", "Files Windows is working with, and changes waiting to be written to disk. Most of the Cached figure below isn't in here, because Windows gives that memory up as soon as a program needs it."),
            new("Shared and other", now.OtherMemory, "Quiet", "What is left. It is mostly memory that several programs share, which would be counted many times if it were added to each of them, and memory held by drivers such as the graphics driver. Windows doesn't say how much is which."),
        ];
        PartsTitle.Text = $"What the {Format.Bytes(now.MemUsed)} in use is made of";
        PartsBar.ColumnDefinitions.Clear();
        PartsBar.Children.Clear();
        foreach (var part in parts)
        {
            var block = new Border { Background = part.Fill, CornerRadius = new CornerRadius(2), Margin = new Thickness(PartsBar.Children.Count == 0 ? 0 : 2, 0, 0, 0), ToolTip = $"{part.Name}: {part.Text}" };
            Grid.SetColumn(block, PartsBar.Children.Count);
            PartsBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(part.Bytes, GridUnitType.Star), MinWidth = 4 });
            PartsBar.Children.Add(block);
        }
        Parts.ItemsSource = parts;
    }

    void ShowCores(SystemSample now, List<SystemSample> history, List<DateTime> times, TimeSpan span)
    {
        while (Cores.Children.Count > now.Cores.Length) Cores.Children.RemoveAt(0);
        while (Cores.Children.Count < now.Cores.Length) Cores.Children.Add(new LineChart { Compact = true, Margin = new Thickness(2) });
        for (var i = 0; i < now.Cores.Length; i++)
        {
            var core = i;
            var chart = (LineChart)Cores.Children[i];
            chart.Show(times, span, [new ChartSeries("", "Cpu", history.Select(s => core < s.Cores.Length ? s.Cores[core] : 0).ToList())], 100, _ => "");
            chart.ToolTip = $"Thread {i}: {Format.Percent(now.Cores[i])}";
        }
    }
}
