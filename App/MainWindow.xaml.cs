using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using RigQueue.Controls;
using RigQueue.Core.Monitoring;
using RigQueue.Core.Queue;
using RigQueue.Pages;

namespace RigQueue;

public sealed class NavItem(string name, string glyph, Func<UserControl> create, Thickness gap) : Vm
{
    public string Name => name;
    public string Glyph => glyph;
    public Func<UserControl> Create => create;
    public Thickness Gap => gap;
    string _count = "";
    /// <summary>How many new things are on the page; empty for none.</summary>
    public string Count { get => _count; set { Set(ref _count, value); Set(ref _spoken, value.Length > 0 ? $"{name}, {value} new" : "", nameof(Spoken)); } }
    string _spoken = "";
    public string Spoken => _spoken.Length > 0 ? _spoken : name;
}

public partial class MainWindow : Window
{
    sealed record StripItem(LineChart Chart, TextBlock Value, string Brush, Func<SystemSample, double> Read, double? Max, Func<SystemSample, string> Text);

    readonly Dictionary<NavItem, UserControl> _pages = [];
    readonly List<StripItem> _strip = [];
    readonly DispatcherTimer _timer;
    readonly TrayIcon _tray;
    bool _closeNow, _failed;
    int _toApprove, _went, _wrong;
    Guid? _notified;

    public MainWindow(string? page)
    {
        InitializeComponent();
        var gap = new Thickness(0, 1, 0, 1);
        NavItem[] items =
        [
            new("Queue", "\uE8FD", () => new QueuePage(), gap), new("Devices", "\uE772", () => new DevicesPage(), gap), new("Messages", "\uE8BD", () => new MessagesPage(), gap), new("AI apps", "\uE99A", () => new AppsPage(), gap),
            new("Performance", "\uE9D9", () => new PerformancePage(), new Thickness(0, 17, 0, 1)), new("Processes", "\uE71D", () => new ProcessesPage(), gap),
            new("Startup apps", "\uE7E8", () => new StartupPage(), gap), new("Users", "\uE77B", () => new UsersPage(), gap), new("Services", "\uE912", () => new ServicesPage(), gap),
            new("Settings", "\uE713", () => new SettingsPage(), new Thickness(0, 17, 0, 1))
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
        App.Board.Changed += () => Dispatcher.BeginInvoke(RefreshAll);
        App.Queue.JobFinished += job => Dispatcher.BeginInvoke(() => OnFinished(job));
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => RefreshAll(), Dispatcher);
        Activated += (_, _) => _failed = false;
        Closing += (_, e) =>
        {
            if (_closeNow) return;
            var p = App.Queue.Preferences;
            if (!p.KeepRunning) { e.Cancel = !MayStop(); return; }
            e.Cancel = true;
            Dispatcher.BeginInvoke(Hide); // a window can't be hidden while it is being closed
            if (p.ToldAboutIcon) return;
            _notified = null;
            _tray!.Notify("RigQueue is still running", "Your queue keeps going. Click the icon by the clock to open it, or right-click it to quit.", false);
            App.Queue.EditPreferences(x => x.ToldAboutIcon = true);
        };
        _tray = new TrayIcon(this);
        _tray.Opened += BringForward;
        _tray.MenuWanted += ShowMenu;
        _tray.NoticeClicked += () =>
        {
            BringForward();
            if (_notified is not { } id) return;
            Nav.SelectedItem = Nav.Items[0];
            ((QueuePage)Page.Content).Select(id);
        };
        Closed += (_, _) => _tray.Dispose();
    }

    static bool MayStop() => App.Queue.RunningCount is var running && running == 0
        || App.Ask(running == 1 ? "A job is still running. Closing RigQueue stops it." : $"{running} jobs are still running. Closing RigQueue stops them.");

    public void Quit()
    {
        if (App.Queue.RunningCount > 0) BringForward(); // so that the question isn't hidden
        if (MayStop()) CloseNow();
    }

    void ShowMenu()
    {
        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        void Item(string label, Action action) { var item = new MenuItem { Header = label }; item.Click += (_, _) => action(); menu.Items.Add(item); }
        Item("Open RigQueue", BringForward);
        Item(App.Queue.QueuePaused ? "Resume queue" : "Pause queue", () => App.Queue.SetQueuePaused(!App.Queue.QueuePaused));
        menu.Items.Add(new Separator());
        Item("Quit RigQueue", Quit);
        SetForegroundWindow(new WindowInteropHelper(this).Handle); // otherwise the menu stays open when you click elsewhere
        menu.IsOpen = true;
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

    bool Showing => IsVisible && WindowState != WindowState.Minimized;

    void RefreshStrip()
    {
        if (!Showing || App.Monitor.Latest is not { } now) return;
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
        Title = toApprove == 0 ? "RigQueue" : $"RigQueue ({toApprove} to approve)";
        if (toApprove > _toApprove && !IsActive)
        {
            FlashWindow(new WindowInteropHelper(this).Handle, true);
            var job = jobs.Last(j => j.State == JobState.Queued && j.NeedsApproval);
            Notify(job.Id, "A job needs your approval", $"{job.AddedBy} wants to run “{job.Name}”.", false);
        }
        _toApprove = toApprove;
        Nav.Items.Cast<NavItem>().First(i => i.Name == "Messages").Count = App.Board.Unseen is > 0 and var unseen ? unseen.ToString() : "";
        Taskbar.ProgressState = _failed ? TaskbarItemProgressState.Error : running > 0 ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.None;
        Taskbar.ProgressValue = _failed ? 1 : 0;
        App.KeepAwake(running > 0);
        _tray.SetTip(running + waiting == 0 ? "RigQueue" : $"RigQueue: {running} running, {waiting} waiting{(App.Queue.QueuePaused ? ", paused" : "")}");
        if (_went + _wrong > 0 && !App.Queue.HasMoreToDo()) Done();
        if (Showing) (Page.Content as IPage)?.Refresh();
    }

    void OnFinished(Job job)
    {
        var wrong = job.State is JobState.Failed or JobState.TimedOut;
        if (wrong) _wrong++;
        else if (job.State == JobState.Succeeded && job.Repeat.Length == 0) _went++;
        if (!wrong || IsActive) return;
        _failed = true;
        FlashWindow(new WindowInteropHelper(this).Handle, true);
        if (App.Queue.Preferences.NotifyFailed) Notify(job.Id, job.State == JobState.TimedOut ? "A job ran out of time" : "A job failed", $"{job.Name}\n{job.Message}", true);
    }

    /// <summary>Nothing is left that could start by itself soon.</summary>
    void Done()
    {
        var (went, wrong) = (_went, _wrong);
        (_went, _wrong) = (0, 0);
        if (IsActive || !App.Queue.Preferences.NotifyDone) return;
        if (went == 0 && wrong == 1 && App.Queue.Preferences.NotifyFailed) return; // that one was just reported
        FlashWindow(new WindowInteropHelper(this).Handle, true);
        static string Count(int n) => n == 1 ? "1 job" : $"{n} jobs";
        Notify(null, "The queue is finished", wrong == 0 ? $"{Count(went)} succeeded." : went == 0 ? $"{Count(wrong)} failed." : $"{Count(went)} succeeded, {wrong} failed.", wrong > 0);
    }

    void Notify(Guid? job, string title, string text, bool warning)
    {
        _notified = job;
        _tray.Notify(title, text, warning);
    }

    public void BringForward()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        RefreshAll();
    }

    public void Leaving() => _closeNow = true;
    public void CloseNow() { Leaving(); Close(); }

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")] static extern bool FlashWindow(IntPtr hwnd, bool invert);
}
