using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RigQueue.Controls;
using RigQueue.Core.Queue;
using RigQueue.Dialogs;

namespace RigQueue.Pages;

public sealed class JobRow(Guid id) : Vm
{
    public Guid Id { get; } = id;
    public Job Job { get; private set; } = new();

    string _name = "", _device = "", _status = "", _detail = "", _time = "", _glyph = "", _addedBy = "", _group = "";
    Brush? _brush;
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Device { get => _device; private set => Set(ref _device, value); }
    public string AddedBy { get => _addedBy; private set => Set(ref _addedBy, value); }
    public string Group { get => _group; private set => Set(ref _group, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string Time { get => _time; private set => Set(ref _time, value); }
    public string Glyph { get => _glyph; private set => Set(ref _glyph, value); }
    public Brush? GlyphBrush { get => _brush; private set => Set(ref _brush, value); }

    public void Update(Job job, string device, DateTime? start)
    {
        Job = job;
        (Name, Device, Group, AddedBy) = (job.Name, device, job.Group, job.AddedBy.Length > 0 ? job.AddedBy : "You");
        var (status, glyph, brush) = job is { State: JobState.Queued, NeedsApproval: true } ? ("Needs approval", "\uE7BA", "Warn") : Describe(job.State);
        (Status, Glyph, GlyphBrush) = (status, glyph, Theme.Brush(brush));
        var usual = App.Queue.Estimate(job);
        Detail = job.State switch
        {
            JobState.Queued when job.Attempt > 0 && job.RetryAt is not null => $"Attempt {job.Attempt} failed. {job.WaitingFor}",
            JobState.Queued => Waiting(job, start) + (RepeatRule.Parse(job.Repeat) is { } rule ? $". Repeats {rule.Describe()}" : ""),
            JobState.Running or JobState.Paused => (job.Attempt > 1 ? $"Attempt {job.Attempt}. " : "") + (usual is { } u ? $"Usually takes {Format.Clock(u)}" : "Running for the first time"),
            JobState.Succeeded => job.PeakReserved == 0 ? "" : (job.PeakUsed > 0 ? $"Used {Format.Bytes(job.PeakUsed)} memory at most ({Format.Bytes(job.PeakReserved)} reserved)" : $"Reserved {Format.Bytes(job.PeakReserved)} memory at most") + $", {job.CpuSeconds:0.0} s of CPU time",
            _ => job.Attempt > 1 ? $"{job.Message} Tried {job.Attempt} times." : job.Message
        };
        Time = job.Started is { } s && (job.IsActive || job.Finished is not null) && job.State != JobState.Queued ? Format.Clock((job.Finished ?? DateTime.Now) - s) : "";
    }

    /// <summary>What it waits for and, when that can be worked out, about when it will start.</summary>
    public static string Waiting(Job job, DateTime? start) =>
        start is { } at && at > DateTime.Now.AddSeconds(30) && !job.WaitingFor.StartsWith("Starts ") ? $"{job.WaitingFor}. Starts around {(at.Date == DateTime.Today ? $"{at:t}" : $"{at:ddd HH:mm}")}" : job.WaitingFor;

    static (string, string, string) Describe(JobState state) => state switch
    {
        JobState.Queued => ("Waiting", "\uE823", "Quiet"), JobState.Running => ("Running", "\uE768", "Cpu"), JobState.Paused => ("Paused", "\uE769", "Warn"),
        JobState.Succeeded => ("Succeeded", "\uE73E", "Good"), JobState.Failed => ("Failed", "\uEA39", "Bad"), JobState.TimedOut => ("Timed out", "\uEA39", "Bad"),
        JobState.Cancelled => ("Cancelled", "\uE711", "Quiet"), JobState.Interrupted => ("Interrupted", "\uE7BA", "Warn"), _ => ("Skipped", "\uE893", "Quiet")
    };
}

public sealed class GroupVm(string name) : Vm
{
    public string Name { get; } = name;
    bool _paused;
    string _count = "", _glyph = "", _tip = "";
    public string Count { get => _count; private set => Set(ref _count, value); }
    public string Glyph { get => _glyph; private set => Set(ref _glyph, value); }
    public string Tip { get => _tip; private set => Set(ref _tip, value); }
    public bool Paused => _paused;

    public void Update(bool paused, int running, int waiting)
    {
        _paused = paused;
        Glyph = paused ? "\uE768" : "\uE769";
        Tip = paused ? $"Resume {Name}" : $"Pause {Name}. Running jobs keep going.";
        Count = (paused ? "paused, " : "") + (running > 0 ? $"{running} running, " : "") + $"{waiting} waiting";
    }
}

public sealed class BlockVm(Guid id) : Vm
{
    public Guid Id { get; } = id;
    string _name = "", _note = "", _tip = "";
    bool _running;
    double _width, _fill;
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Note { get => _note; set => Set(ref _note, value); }
    public string Tip { get => _tip; set => Set(ref _tip, value); }
    public bool Running { get => _running; set => Set(ref _running, value); }
    public double Width { get => _width; set => Set(ref _width, value); }
    public double FillWidth { get => _fill; set => Set(ref _fill, value); }
}

public sealed class LaneVm(string id) : Vm
{
    public string Id { get; } = id;
    string _name = "", _detail = "", _empty = "";
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public string Empty { get => _empty; set => Set(ref _empty, value); }
    public ObservableCollection<BlockVm> Blocks { get; } = [];
}

public partial class QueuePage : UserControl, IPage
{
    readonly ObservableCollection<JobRow> _rows = [];
    readonly ObservableCollection<LaneVm> _lanes = [];
    readonly ObservableCollection<GroupVm> _groups = [];
    LogTail _log = new();
    bool _showUsage;
    (Guid Id, DateTime? Finished, List<UsagePoint> Points)? _usage;
    string _actionKey = "";

    public QueuePage()
    {
        InitializeComponent();
        Table.ItemsSource = _rows;
        Lanes.ItemsSource = _lanes;
        Groups.ItemsSource = _groups;
        Table.ContextMenu = new ContextMenu();
        Table.ContextMenuOpening += (_, e) =>
        {
            Table.ContextMenu.Items.Clear();
            foreach (var (label, action) in ActionsFor(Selected())) { var item = new MenuItem { Header = label }; item.Click += (_, _) => action(); Table.ContextMenu.Items.Add(item); }
            if (Table.ContextMenu.Items.Count == 0) e.Handled = true;
        };
    }

    List<JobRow> Selected() => Table.SelectedItems.Cast<JobRow>().ToList();

    public void Refresh()
    {
        var jobs = App.Queue.Jobs();
        var devices = App.Queue.Devices();
        var starts = App.Queue.StartTimes();
        var names = devices.ToDictionary(d => d.Id, d => d.Name);

        // Running first, then the line in order, then finished work with the newest on top.
        var ordered = jobs.Where(j => j.IsActive).Concat(jobs.Where(j => j.State == JobState.Queued)).Concat(jobs.Where(j => j.IsFinished).OrderByDescending(j => j.Finished)).ToList();
        var known = _rows.ToDictionary(r => r.Id);
        var wanted = ordered.Select(j =>
        {
            var row = known.GetValueOrDefault(j.Id) ?? new JobRow(j.Id);
            row.Update(j, names.GetValueOrDefault(j.DeviceId, "Removed device"), starts.TryGetValue(j.Id, out var at) ? at : null);
            return row;
        }).ToList();
        _rows.Sync(wanted);
        if (Table.SelectedItem is null && _rows.Count > 0) Table.SelectedIndex = 0;

        var pending = jobs.Where(j => j is { State: JobState.Queued, NeedsApproval: true }).ToList();
        Approval.Visibility = pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var from = pending.Select(j => j.AddedBy).Distinct().ToList();
        ApprovalText.Text = pending.Count == 0 ? "" : $"{(pending.Count == 1 ? "1 job" : $"{pending.Count} jobs")} from {(from.Count == 1 ? from[0] : $"{from.Count} apps")} won't run until you approve {(pending.Count == 1 ? "it" : "them")}.";

        RefreshGroups(jobs);
        RefreshLanes(devices, jobs, starts);
        PauseButton.Content = App.Queue.QueuePaused ? "Resume queue" : "Pause queue";
        ClearButton.IsEnabled = jobs.Any(j => j.IsFinished);
        EmptyHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Table.Visibility = Output.Visibility = _rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefreshOutput();
    }

    void RefreshGroups(List<Job> jobs)
    {
        var known = _groups.ToDictionary(g => g.Name, StringComparer.OrdinalIgnoreCase);
        var paused = App.Queue.PausedGroups();
        // A paused group stays visible without jobs; otherwise the next one added to it would wait for no visible reason.
        _groups.Sync(jobs.Where(j => !j.IsFinished && j.Group.Length > 0).Select(j => j.Group).Concat(paused).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).Select(name =>
        {
            var g = known.GetValueOrDefault(name) ?? new GroupVm(name);
            var mine = jobs.Where(j => j.Group.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            g.Update(paused.Contains(name, StringComparer.OrdinalIgnoreCase), mine.Count(j => j.IsActive), mine.Count(j => j.State == JobState.Queued));
            return g;
        }).ToList());
        Groups.Visibility = _groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        GroupColumn.Visibility = jobs.Any(j => j.Group.Length > 0) ? Visibility.Visible : Visibility.Collapsed;
    }

    void ToggleGroup(object sender, RoutedEventArgs e)
    {
        var g = (GroupVm)((Button)sender).DataContext;
        App.Queue.SetGroupPaused(g.Name, !g.Paused);
    }

    void RefreshLanes(List<Device> devices, List<Job> jobs, Dictionary<Guid, DateTime> starts)
    {
        var known = _lanes.ToDictionary(l => l.Id);
        var wanted = new List<LaneVm>();
        foreach (var d in devices)
        {
            var status = App.Watcher.Status(d);
            var mine = jobs.Where(j => j.DeviceId == d.Id && !j.IsFinished).OrderBy(j => !j.IsActive).ToList();
            var lane = known.GetValueOrDefault(d.Id) ?? new LaneVm(d.Id);
            lane.Name = d.Name;
            lane.Detail = !status.Online ? status.Message : d.Paused ? "Paused" : mine.Count(j => j.IsActive) is var active && active > d.Slots ? $"{active} side by side" : d.Slots == 1 ? "One at a time" : $"Up to {d.Slots} at once";
            lane.Empty = mine.Count > 0 ? "" : status.Online ? "Free" : "Offline";

            var blocks = lane.Blocks.ToDictionary(b => b.Id);
            var shown = new List<BlockVm>();
            foreach (var job in mine.Take(8))
            {
                var b = blocks.GetValueOrDefault(job.Id) ?? new BlockVm(job.Id);
                b.Name = job.Name;
                b.Running = job.IsActive;
                b.Width = job.IsActive ? 230 : 128;
                b.FillWidth = 0;
                if (job.IsActive)
                {
                    var elapsed = DateTime.Now - job.Started!.Value;
                    var usual = App.Queue.Estimate(job);
                    b.Note = (job.State == JobState.Paused ? "Paused at " : "") + Format.Clock(elapsed) + (usual is { } u ? $" of about {Format.Clock(u)}" : "");
                    if (usual is { TotalSeconds: > 0 } total) b.FillWidth = 227 * Math.Clamp(elapsed / total, 0, 1);
                }
                else b.Note = starts.TryGetValue(job.Id, out var at) && at > DateTime.Now.AddSeconds(30) ? $"Around {(at.Date == DateTime.Today ? $"{at:t}" : $"{at:ddd HH:mm}")}" : job.WaitingFor;
                b.Tip = $"{job.Name}: {(job.IsActive ? b.Note : JobRow.Waiting(job, starts.TryGetValue(job.Id, out var start) ? start : null))}";
                shown.Add(b);
            }
            lane.Blocks.Sync(shown);
            wanted.Add(lane);
        }
        _lanes.Sync(wanted);
    }

    // ---- output and actions for the selected job ----

    void RefreshOutput()
    {
        var selected = Selected();
        ShowActions(selected);
        if (Table.SelectedItem is not JobRow row) return;
        OutputTitle.Text = selected.Count > 1 ? $"{selected.Count} jobs selected" : row.Name;
        OutputNote.Text = selected.Count > 1 ? "" : row.Job.Command.ReplaceLineEndings("  ");
        OutputNote.ToolTip = row.Job.Command;

        ShowUsage(selected.Count == 1 ? row.Job : null);
        var asking = selected.All(r => r.Job is { State: JobState.Queued, NeedsApproval: true });
        LogBox.TextWrapping = asking ? TextWrapping.Wrap : TextWrapping.NoWrap; // so that nothing hides past the right edge
        if (asking)
        {
            // Show everything that would run, exactly as it would run.
            var request = string.Join("\n\n\n", selected.Select(Request));
            if (LogBox.Text != request) { LogBox.Text = request; LogBox.ScrollToHome(); }
            _log = new LogTail(); // the output starts from scratch once it's approved
            LogHint.Text = "";
            return;
        }

        var atEnd = LogBox.VerticalOffset + LogBox.ViewportHeight >= LogBox.ExtentHeight - 4;
        var (reset, text) = _log.Read(App.Queue.LogPath(row.Id));
        if (reset) LogBox.Clear();
        if (text.Length > 0)
        {
            LogBox.AppendText(text);
            if (LogBox.Text.Length > 600_000) LogBox.Text = "[Earlier output is in the log file.]\n" + LogBox.Text[^300_000..];
        }
        if (reset || text.Length > 0 && atEnd) LogBox.ScrollToEnd();
        LogHint.Text = LogBox.Text.Length > 0 ? "" : row.Job.State == JobState.Queued ? "Output appears here once the job starts." : row.Job.IsActive ? "No output yet." : "This job printed nothing.";
    }

    void SwitchView(object sender, RoutedEventArgs e)
    {
        _showUsage = !_showUsage;
        RefreshOutput();
    }

    void ShowUsage(Job? job)
    {
        // A finished run doesn't change any more, so read its file only once.
        if (job is null || job.Started is null || job.State == JobState.Queued) _usage = null;
        else if (job.IsActive || _usage is not { } known || known.Id != job.Id || known.Finished != job.Finished) _usage = (job.Id, job.Finished, App.Queue.Usage(job.Id));
        var points = _usage?.Points ?? [];
        ViewButton.Visibility = points.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ViewButton.Content = _showUsage ? "Show output" : "Show usage";
        var show = _showUsage && points.Count > 1;
        UsageView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        LogView.Visibility = LogHint.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        if (!show) return;

        var times = points.Select(p => p.Time).ToList();
        var span = times[^1] - times[0];
        CpuChart.Ends = MemoryChart.Ends = ($"{times[0]:T}", job!.IsActive ? "Now" : $"{times[^1]:T}");
        double busiest = points.Max(p => p.Cpu), most = points.Max(p => p.Memory), reserved = points.Max(p => p.Reserved);
        var measured = most > 0; // older recordings only have the reserved memory
        CpuNote.Text = $"CPU, {Format.Percent(points.Average(p => p.Cpu))} on average, {Format.Percent(busiest)} at most";
        MemoryNote.Text = measured ? $"Memory, {Format.Bytes(most)} at most ({Format.Bytes(reserved)} reserved)" : $"Reserved memory, {Format.Bytes(reserved)} at most";
        CpuChart.Show(times, span, [new ChartSeries("CPU", "Cpu", points.Select(p => p.Cpu).ToList())], new double[] { 5, 10, 25, 50, 100 }.First(m => busiest <= m), Format.Percent);
        MemoryChart.Show(times, span, [new ChartSeries(measured ? "Memory" : "Reserved memory", "Memory", points.Select(p => measured ? p.Memory : p.Reserved).ToList())], null, Format.Bytes);
    }

    static string Request(JobRow row)
    {
        var j = row.Job;
        var where = j.Shell switch { ShellKind.Cmd => "in Command Prompt", ShellKind.PowerShell => "in PowerShell", _ => "in the device's own shell" };
        var text = new StringBuilder($"{j.AddedBy} wants to run this on {row.Device}, {where}:\n\n{j.Command}\n\nFolder: {(j.WorkingDir.Length > 0 ? j.WorkingDir : "not set")}");
        var lines = j.Command.Count(c => c == '\n') + 1;
        if (lines > 1) text.Insert(0, $"This command has {lines} lines. Scroll down to see all of it.\n\n");
        var when = new List<string>();
        if (j.AfterJobId is { } after) when.Add($"after “{App.Queue.Jobs().Find(x => x.Id == after)?.Name ?? "a removed job"}” succeeds");
        if (j.NotBefore is { } at) when.Add($"from {at:g}");
        if (j.MaxCpu is { } cpu) when.Add($"when CPU use is below {cpu:0.#}%");
        if (j.MaxGpu is { } gpu) when.Add($"when GPU use is below {gpu:0.#}%");
        if (j.MinFreeMemoryGb is { } memory) when.Add($"when {memory:0.#} GB memory is free");
        text.Append($"\nStarts: {(when.Count > 0 ? string.Join(", ", when) : "as soon as it's approved and it's next in line")}");
        if (RepeatRule.Parse(j.Repeat) is { } rule) text.Append($"\nRepeats: {rule.Describe()}, without asking again");
        if (j.MaxMemoryGb is { } most) text.Append($"\nMemory limit: {most:0.##} GB reserved");
        if (j.TimeoutMinutes is { } limit) text.Append($"\nTime limit: {limit:0.##} minutes");
        if (j.Retries > 0) text.Append($"\nIf it fails: tries again up to {j.Retries} times");
        return text.ToString();
    }

    public void Select(Guid id)
    {
        if (_rows.FirstOrDefault(r => r.Id == id) is not { } row) return;
        Table.SelectedItem = row;
        Table.ScrollIntoView(row);
    }

    void Review(object sender, RoutedEventArgs e)
    {
        if (_rows.FirstOrDefault(r => r.Job is { State: JobState.Queued, NeedsApproval: true }) is not { } row) return;
        Table.SelectedItem = row;
        Table.ScrollIntoView(row);
    }

    void ShowActions(List<JobRow> rows)
    {
        // Rebuilding buttons under the pointer would swallow clicks, so only do it when the set changes.
        var key = string.Join(',', rows.Select(r => $"{r.Id}{r.Job.State}{r.Job.OnHold}{r.Job.NeedsApproval}"));
        if (key == _actionKey) return;
        _actionKey = key;
        Actions.Children.Clear();
        foreach (var (label, action) in ActionsFor(rows).Take(5))
        {
            var b = new Button { Content = label, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5), FontSize = 12 };
            b.Click += (_, _) => action();
            if (label.StartsWith("Approve")) b.SetResourceReference(StyleProperty, "AccentButtonStyle");
            Actions.Children.Add(b);
        }
    }

    List<(string, Action)> ActionsFor(List<JobRow> rows)
    {
        var list = new List<(string, Action)>();
        if (rows.Count == 0) return list;
        var ids = rows.Select(r => r.Id).ToList();
        var jobs = rows.Select(r => r.Job).ToList();
        void Each(Action<Guid> action) { foreach (var id in ids) action(id); }

        if (jobs.All(j => j.IsActive))
        {
            if (jobs.Count == 1)
            {
                var pause = jobs[0].State == JobState.Running;
                list.Add((pause ? "Pause" : "Resume", async () =>
                {
                    if (!await Task.Run(() => App.Queue.SetJobPaused(ids[0], pause))) App.Tell($"{rows[0].Device} can't pause this job.");
                }));
            }
            list.Add(("Stop", () => Each(id => App.Queue.Cancel(id))));
        }
        else if (jobs.All(j => j is { State: JobState.Queued, NeedsApproval: true }))
        {
            list.Add((jobs.Count == 1 ? "Decline" : "Decline all", () => App.Queue.Decline(ids)));
            if (jobs.Count == 1) list.Add(("Edit", () => Edit(jobs[0])));
            list.Add((jobs.Count == 1 ? "Approve" : "Approve all", () => App.Queue.Approve(ids)));
        }
        else if (jobs.All(j => j.State == JobState.Queued))
        {
            if (jobs.Count == 1)
            {
                list.Add(("Edit", () => Edit(jobs[0])));
                list.Add(("Move up", () => App.Queue.Move(ids[0], -1)));
                list.Add(("Move down", () => App.Queue.Move(ids[0], 1)));
            }
            var hold = !jobs.All(j => j.OnHold);
            list.Add((hold ? "Hold" : "Release", () => Each(id => App.Queue.SetHold(id, hold))));
            if (!jobs.Any(j => j.NeedsApproval)) list.Add(("Start now", () => Each(id => { if (App.Queue.StartNow(id) is { } problem) App.Tell(problem); })));
            if (jobs.Count == 1)
            {
                list.Add(("Move to the front", () => App.Queue.Move(ids[0], -1, true)));
                list.Add(("Move to the end", () => App.Queue.Move(ids[0], 1, true)));
                list.Add(("Duplicate", () => Duplicate(jobs[0])));
            }
            list.Add(("Remove", () => App.Queue.Remove(ids)));
        }
        else if (jobs.All(j => j.IsFinished))
        {
            list.Add(("Run again", () => Each(id => App.Queue.RunAgain(id))));
            if (jobs.Count == 1) list.Add(("Duplicate and edit", () => Duplicate(jobs[0])));
            list.Add(("Remove", () => App.Queue.Remove(ids)));
            if (jobs.Count == 1) list.Add(("Show log file", () => ShowLogFile(ids[0])));
        }
        return list;
    }

    static void ShowLogFile(Guid id)
    {
        var path = App.Queue.LogPath(id);
        if (File.Exists(path)) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
        else App.Tell("This job has no log file because it printed nothing.");
    }

    void SelectionMoved(object sender, SelectionChangedEventArgs e) => RefreshOutput();
    void BlockClicked(object sender, RoutedEventArgs e)
    {
        Select(((BlockVm)((Button)sender).DataContext).Id);
    }

    void AddJob(object sender, RoutedEventArgs e) => new JobDialog(null, false) { Owner = Window.GetWindow(this) }.ShowDialog();
    void Duplicate(Job job) => new JobDialog(job, true) { Owner = Window.GetWindow(this) }.ShowDialog();
    void Edit(Job job) => new JobDialog(job, false) { Owner = Window.GetWindow(this) }.ShowDialog();
    void EditClicked(object sender, MouseButtonEventArgs e) { if (e.OriginalSource is FrameworkElement { DataContext: JobRow { Job.State: JobState.Queued } row }) Edit(row.Job); }
    void ClearFinished(object sender, RoutedEventArgs e) => App.Queue.ClearFinished();
    void TogglePause(object sender, RoutedEventArgs e) => App.Queue.SetQueuePaused(!App.Queue.QueuePaused);

    void TableKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete) return;
        e.Handled = true;
        App.Queue.Remove(Selected().Where(r => !r.Job.IsActive).Select(r => r.Id)); // a running job is never stopped by a stray key press
    }
}

/// <summary>Follows a log file as it grows.</summary>
public sealed class LogTail
{
    const int Window = 256 * 1024;
    string _path = "";
    long _position;
    Decoder _decoder = Encoding.UTF8.GetDecoder();

    public (bool Reset, string Text) Read(string path)
    {
        var reset = path != _path;
        try
        {
            if (!File.Exists(path))
            {
                reset |= _position > 0;
                (_path, _position) = (path, 0);
                return (reset, "");
            }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            reset |= file.Length < _position;
            var skipped = false;
            if (reset)
            {
                (_path, _decoder) = (path, Encoding.UTF8.GetDecoder());
                _position = Math.Max(0, file.Length - Window);
                skipped = _position > 0;
            }
            if (file.Length == _position) return (reset, "");
            file.Position = _position;
            var bytes = new byte[Math.Min(file.Length - _position, Window)];
            var got = file.ReadAtLeast(bytes, bytes.Length, false);
            _position += got;
            var chars = new char[got + 4];
            var text = new string(chars, 0, _decoder.GetChars(bytes, 0, got, chars, 0));
            if (skipped) text = "[Earlier output is in the log file.]\n" + text[(text.IndexOf('\n') + 1)..];
            return (reset, LogText.Clean(text));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, ""); } // try again next time
    }
}
