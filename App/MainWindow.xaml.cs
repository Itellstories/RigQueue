using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using TaskDeck.Controls;
using TaskDeck.Core.Monitoring;
using TaskDeck.Core.Queue;
using TaskDeck.Pages;

namespace TaskDeck;

public sealed record NavItem(string Name, string Glyph, Func<UserControl> Create, Thickness Gap);

public partial class MainWindow : Window
{
    sealed record StripItem(LineChart Chart, TextBlock Value, string Brush, Func<SystemSample, double> Read, double? Max, Func<SystemSample, string> Text);

    readonly Dictionary<NavItem, UserControl> _pages = [];
    readonly List<StripItem> _strip = [];
    readonly DispatcherTimer _timer;
    bool _closeNow, _failed;
    int _toApprove;

    public MainWindow(string? page)
    {
        InitializeComponent();
        var gap = new Thickness(0, 1, 0, 1);
        NavItem[] items =
        [
            new("Queue", "\uE8FD", () => new QueuePage(), gap), new("Devices", "\uE772", () => new DevicesPage(), gap), new("AI apps", "\uE99A", () => new AppsPage(), gap),
            new("Performance", "\uE9D9", () => new PerformancePage(), new Thickness(0, 17, 0, 1)), new("Processes", "\uE71D", () => new ProcessesPage(), gap),
            new("Startup apps", "\uE7E8", () => new StartupPage(), gap), new("Users", "\uE77B", () => new UsersPage(), gap), new("Services", "\uE912", () => new ServicesPage(), gap)
        ];
        AddStrip("CPU", "Cpu", s => s.Cpu, 100, s => Format.Percent(s.Cpu));
        AddStrip("Memory", "Memory", s => s.MemPercent, 100, s => Format.Percent(s.MemPercent));
        AddStrip("Disk", "Disk", s => s.DiskPeak, 100, s => Format.Percent(s.DiskPeak));
        AddStrip("GPU", "Gpu", s => s.GpuPeak, 100, s => s.Gpus.Count == 0 ? "None" : Format.Percent(s.GpuPeak));
        AddStrip("Network", "Network", s => s.NetBps, null, s => Format.Bits(s.NetBps));

        Nav.ItemsSource = items;
        Nav.SelectedItem = items.FirstOrDefault(i => i.Name.StartsWith(page ?? "Queue", StringComparison.OrdinalIgnoreCase)) ?? items[0];
        App.Monitor.Sampled += () => Dispatcher.BeginInvoke(RefreshStrip, DispatcherPriority.Background);
        App.Queue.Changed += () => Dispatcher.BeginInvoke(RefreshAll);
        App.Queue.JobFinished += job => Dispatcher.BeginInvoke(() => OnFinished(job));
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => RefreshAll(), Dispatcher);
        Activated += (_, _) => _failed = false;
        Closing += (_, e) =>
        {
            var running = App.Queue.RunningCount;
            if (running > 0 && !_closeNow && !App.Ask(running == 1 ? "A job is still running. Closing Task Deck stops it." : $"{running} jobs are still running. Closing Task Deck stops them.")) e.Cancel = true;
        };
    }

    void AddStrip(string name, string brush, Func<SystemSample, double> read, double? max, Func<SystemSample, string> text)
    {
        var chart = new LineChart { Compact = true, Width = 52, Height = 24 };
        var label = new TextBlock { Style = (Style)FindResource("Dim"), Text = name, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var value = new TextBlock { Style = (Style)FindResource("Body"), MinWidth = 36, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var button = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { chart, label, value } },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 3, 6, 3), ToolTip = $"Open the {name} graphs"
        };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => OpenPerformance(brush);
        Strip.Children.Add(button);
        _strip.Add(new StripItem(chart, value, brush, read, max, text));
    }

    void OpenPerformance(string resource)
    {
        Nav.SelectedItem = Nav.Items.Cast<NavItem>().First(i => i.Name == "Performance");
        ((PerformancePage)Page.Content).Select(resource);
    }

    void NavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedItem is not NavItem item) return;
        if (!_pages.TryGetValue(item, out var page)) _pages[item] = page = item.Create();
        Page.Content = page;
        ((IPage)page).Refresh();
    }

    void RefreshStrip()
    {
        if (WindowState == WindowState.Minimized || App.Monitor.Latest is not { } now) return;
        var span = TimeSpan.FromMinutes(1);
        var history = App.Monitor.History(span);
        var times = history.Select(s => s.Time).ToList();
        foreach (var s in _strip)
        {
            s.Value.Text = s.Text(now);
            s.Chart.Show(times, span, [new ChartSeries("", s.Brush, history.Select(s.Read).ToList())], s.Max, _ => "");
        }
    }

    void RefreshAll()
    {
        var jobs = App.Queue.Jobs();
        int running = jobs.Count(j => j.IsActive), waiting = jobs.Count(j => j.State == JobState.Queued), toApprove = jobs.Count(j => j.State == JobState.Queued && j.NeedsApproval);
        QueueText.Text = App.Queue.SaveError is { } error ? "The queue can't be saved: " + error
            : (App.Queue.QueuePaused ? "Queue paused, " : "") + (running + waiting == 0 ? "no jobs waiting" : $"{running} running, {waiting} waiting") + (toApprove == 0 ? "" : toApprove == 1 ? ", 1 needs approval" : $", {toApprove} need approval");
        Title = toApprove == 0 ? "Task Deck" : $"Task Deck ({toApprove} to approve)";
        if (toApprove > _toApprove && !IsActive) FlashWindow(new WindowInteropHelper(this).Handle, true);
        _toApprove = toApprove;
        Taskbar.ProgressState = _failed ? TaskbarItemProgressState.Error : running > 0 ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.None;
        Taskbar.ProgressValue = _failed ? 1 : 0;
        App.KeepAwake(running > 0);
        if (WindowState != WindowState.Minimized) (Page.Content as IPage)?.Refresh();
    }

    void OnFinished(Job job)
    {
        if (IsActive) return;
        if (job.State is JobState.Failed or JobState.TimedOut) _failed = true;
        var left = App.Queue.Jobs().Any(j => j.IsActive || j.State == JobState.Queued);
        if (_failed || !left) FlashWindow(new WindowInteropHelper(this).Handle, true); // only when there is something to look at
    }

    public void BringForward()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void CloseNow() { _closeNow = true; Close(); }

    [DllImport("user32.dll")] static extern bool FlashWindow(IntPtr hwnd, bool invert);
}
