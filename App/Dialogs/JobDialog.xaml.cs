using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using RigQueue.Core.Queue;

namespace RigQueue.Dialogs;

public partial class JobDialog : Window
{
    sealed record ShellChoice(string Label, ShellKind Kind);
    sealed record AfterChoice(string Name, Guid? Id);
    /// <param name="Days">What goes before the time in a <see cref="RepeatRule"/>; "every" for an interval, empty for no repeat.</param>
    sealed record RepeatChoice(string Label, string Days);

    static string _lastDevice = Device.ThisPcId, _lastFolder = "", _lastGroup = "";
    static ShellKind _lastShell = ShellKind.Cmd;

    readonly Job _job;
    readonly bool _editing;

    /// <param name="source">The job to edit or copy; null for a new one.</param>
    public JobDialog(Job? source, bool copy)
    {
        InitializeComponent();
        _editing = source is not null && !copy;
        _job = source?.Clone() ?? new Job { DeviceId = _lastDevice, WorkingDir = _lastFolder, Shell = _lastShell, Group = _lastGroup };
        if (copy) _job = new Job
        {
            Name = _job.Name, Command = _job.Command, Shell = _job.Shell, WorkingDir = _job.WorkingDir, DeviceId = _job.DeviceId, MaxCpu = _job.MaxCpu,
            MaxGpu = _job.MaxGpu, MinFreeMemoryGb = _job.MinFreeMemoryGb, TimeoutMinutes = _job.TimeoutMinutes, Retries = _job.Retries,
            MaxMemoryGb = _job.MaxMemoryGb, Group = _job.Group, Uses = _job.Uses, Repeat = _job.Repeat
        };
        if (_editing) { Title = "Edit job"; SaveButton.Content = "Save changes"; SplitBox.Visibility = Visibility.Collapsed; }

        var after = App.Queue.Jobs().Where(j => j.Id != _job.Id && (!j.IsFinished || j.Id == _job.AfterJobId)).Select(j => new AfterChoice(j.Name, j.Id)).Prepend(new AfterChoice("Doesn't depend on another job", null)).ToList();
        AfterBox.ItemsSource = after;
        AfterBox.SelectedItem = after.Find(a => a.Id == _job.AfterJobId) ?? after[0];

        CommandBox.Text = _job.Command;
        NameBox.Text = _job.Name;
        FolderBox.Text = _job.WorkingDir;
        static string Show(double? v) => v?.ToString("0.##") ?? "";
        (CpuBox.Text, GpuBox.Text, MemoryBox.Text, LimitBox.Text) = (Show(_job.MaxCpu), Show(_job.MaxGpu), Show(_job.MinFreeMemoryGb), Show(_job.TimeoutMinutes));
        (MaxMemoryBox.Text, GroupBox.Text, UsesBox.Text) = (Show(_job.MaxMemoryGb), _job.Group, string.Join(", ", _job.Uses));
        var rule = RepeatRule.Parse(_job.Repeat);
        var repeats = new List<RepeatChoice> { new("Doesn't repeat", ""), new("Every day at", "daily"), new("Monday to Friday at", "weekdays") };
        repeats.AddRange(new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday }.Select(d => new RepeatChoice($"Every {d} at", d.ToString()[..3].ToLowerInvariant())));
        repeats.Add(new("Every so many minutes", "every"));
        var days = _job.Repeat.Split(' ')[0];
        if (repeats.All(r => r.Days != days)) repeats.Add(new($"{char.ToUpper(rule!.DayText()[0])}{rule.DayText()[1..]} at", days)); // a mix of days, set by an app
        RepeatBox.ItemsSource = repeats;
        RepeatBox.SelectedItem = repeats.Find(r => r.Days == days);
        RepeatValue.Text = rule is null ? "" : rule.Minutes is { } every ? Show(every) : rule.At.ToString("t");
        RetryBox.Text = _job.Retries > 0 ? _job.Retries.ToString() : "";
        if (_job.NotBefore is { } at) { DateBox.SelectedDate = at.Date; TimeBox.Text = at.ToString("t"); }
        When.IsExpanded = _job.AfterJobId is not null || _job.NotBefore is not null || _job.MaxCpu is not null || _job.MaxGpu is not null || _job.MinFreeMemoryGb is not null || _job.Repeat.Length > 0 || _job.Uses.Length > 0;
        Trouble.IsExpanded = _job.TimeoutMinutes is not null || _job.MaxMemoryGb is not null || _job.Retries > 0;

        var devices = App.Queue.Devices();
        DeviceBox.ItemsSource = devices;
        DeviceBox.SelectedItem = devices.Find(d => d.Id == _job.DeviceId) ?? devices[0];
        Loaded += (_, _) => CommandBox.Focus();
        // It grows when a section is opened. Keep the buttons on the screen.
        MaxHeight = SystemParameters.WorkArea.Height;
        SizeChanged += (_, _) => { if (IsLoaded && Top + ActualHeight > SystemParameters.WorkArea.Bottom && Top > SystemParameters.WorkArea.Top) Top = Math.Max(SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Bottom - ActualHeight); };
    }

    void DeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeviceBox.SelectedItem is not Device d) return;
        ShellChoice cmd = new("Command Prompt", ShellKind.Cmd), powershell = new("PowerShell", ShellKind.PowerShell);
        List<ShellChoice> choices = d.Kind switch
        {
            DeviceKind.Android => [new("The phone's own shell", ShellKind.Device), new("Command Prompt on this PC, for adb and Gradle", ShellKind.Cmd), new("PowerShell on this PC, for adb and Gradle", ShellKind.PowerShell)],
            DeviceKind.Ssh when d.Os == RemoteOs.Posix => [new("Shell (sh)", ShellKind.Device)],
            DeviceKind.Ssh when d.Os == RemoteOs.Windows => [cmd, powershell],
            DeviceKind.Ssh => [new("That computer's usual shell", ShellKind.Device)],
            _ => [cmd, powershell]
        };
        var current = (ShellBox.SelectedItem as ShellChoice)?.Kind ?? _job.Shell;
        ShellBox.ItemsSource = choices;
        ShellBox.SelectedItem = choices.Find(c => c.Kind == current) ?? choices[0];
        BrowseButton.IsEnabled = d.Kind != DeviceKind.Ssh;
        DeviceHint.Text = d.Kind switch
        {
            DeviceKind.Attached => $"The command runs on this PC while it has {d.Name} to itself. It can read the device's id from RIGQUEUE_DEVICE_ID{(d.SerialPort.Length > 0 ? " and its port from RIGQUEUE_PORT" : "")}.",
            DeviceKind.Android => "Commands on this PC get this phone in ANDROID_SERIAL, so adb and Gradle pick it by themselves.",
            DeviceKind.Ssh => "The folder is a path on that computer.",
            _ => ""
        };
        DeviceHint.Visibility = DeviceHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void RepeatChanged(object sender, SelectionChangedEventArgs e)
    {
        var days = ((RepeatChoice)RepeatBox.SelectedItem).Days;
        RepeatMore.Visibility = days.Length > 0 ? Visibility.Visible : Visibility.Hidden;
        RepeatUnit.Text = days == "every" ? "minutes" : "time, such as 02:30";
    }

    void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog();
        if (Directory.Exists(FolderBox.Text)) dialog.InitialDirectory = FolderBox.Text;
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    void Save(object sender, RoutedEventArgs e)
    {
        Problem.Visibility = Visibility.Collapsed;
        if (Read() is { } problem) { Problem.Text = problem; Problem.Visibility = Visibility.Visible; return; }
        if (_editing)
        {
            if (App.Queue.Update(_job) is { } refused) { Problem.Text = refused; Problem.Visibility = Visibility.Visible; return; }
        }
        else
        {
            var lines = _job.Command.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (SplitBox.IsChecked == true && lines.Length > 1)
                App.Queue.Add(lines.Select(line =>
                {
                    var j = _job.Clone(); // no series yet, so each line repeats by itself
                    (j.Id, j.Command, j.Name) = (Guid.NewGuid(), line, _job.Name.Length > 0 ? $"{_job.Name}: {Short(line)}" : Short(line));
                    return j;
                }));
            else
            {
                if (_job.Name.Length == 0) _job.Name = Short(lines[0]);
                App.Queue.Add([_job]);
            }
            (_lastDevice, _lastFolder, _lastShell, _lastGroup) = (_job.DeviceId, _job.WorkingDir, _job.Shell, _job.Group);
        }
        DialogResult = true;
    }

    static string Short(string s) => s.Length <= 60 ? s : s[..59] + "…";

    /// <summary>Copies the form into the job. Returns what needs fixing, or null.</summary>
    string? Read()
    {
        if (string.IsNullOrWhiteSpace(CommandBox.Text)) return "Enter the command to run.";
        var device = (Device)DeviceBox.SelectedItem;
        var folder = FolderBox.Text.Trim();
        var shell = ((ShellChoice)ShellBox.SelectedItem).Kind;
        var local = device.Kind is DeviceKind.ThisPc or DeviceKind.Attached || device.Kind == DeviceKind.Android && shell != ShellKind.Device;
        if (local && folder.Length > 0 && !Directory.Exists(folder)) { FolderBox.Focus(); return $"The folder {folder} doesn't exist."; }

        double? cpu = null, gpu = null, memory = null, limit = null, retries = null, most = null;
        foreach (var (box, name, min, max, set) in new (TextBox, string, double, double, Action<double?>)[]
        {
            (CpuBox, "CPU below", 1, 100, v => cpu = v), (GpuBox, "GPU below", 1, 100, v => gpu = v), (MemoryBox, "Free memory", 0.1, 4096, v => memory = v),
            (LimitBox, "Stop after", 0.1, 100000, v => limit = v), (RetryBox, "Try again", 0, 100, v => retries = v),
            (MaxMemoryBox, "Stop above", 0.1, 4096, v => most = v)
        })
        {
            var text = box.Text.Trim();
            if (text.Length == 0) { set(null); continue; }
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) || value < min || value > max) { var trouble = box == LimitBox || box == RetryBox || box == MaxMemoryBox; When.IsExpanded |= !trouble; Trouble.IsExpanded |= trouble; box.Focus(); return $"{name} must be a number from {min} to {max}."; }
            set(value);
        }

        DateTime? notBefore = null;
        if (TimeBox.Text.Trim() is { Length: > 0 } time)
        {
            if (!TimeOnly.TryParse(time, CultureInfo.CurrentCulture, out var t)) { When.IsExpanded = true; TimeBox.Focus(); return "Enter the start time like 22:30."; }
            notBefore = (DateBox.SelectedDate ?? DateTime.Today) + t.ToTimeSpan();
            if (DateBox.SelectedDate is null && notBefore < DateTime.Now) notBefore = notBefore.Value.AddDays(1); // 07:00 typed at night means tomorrow
        }
        else if (DateBox.SelectedDate is { } date) notBefore = date;

        var repeat = "";
        if (((RepeatChoice)RepeatBox.SelectedItem).Days is { Length: > 0 } days)
        {
            var value = RepeatValue.Text.Trim();
            RepeatRule? rule;
            if (days == "every") rule = double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out var minutes) ? RepeatRule.Parse(string.Create(CultureInfo.InvariantCulture, $"every {minutes:0.##}m")) : null;
            else rule = TimeOnly.TryParse(value, CultureInfo.CurrentCulture, out var at) ? RepeatRule.Parse(string.Create(CultureInfo.InvariantCulture, $"{days} {at:HH:mm}")) : null;
            if (rule is null) { When.IsExpanded = true; RepeatValue.Focus(); return days == "every" ? "Enter how many minutes apart it repeats, at least 1." : "Enter the time it repeats at, like 02:30."; }
            repeat = rule.ToString();
        }
        // With a new rhythm, the start time worked out from the old one means nothing any more.
        if (_editing && repeat != _job.Repeat && notBefore?.ToString("g") == _job.NotBefore?.ToString("g")) notBefore = null;

        (_job.Repeat, _job.MaxMemoryGb, _job.Group) = (repeat, most, GroupBox.Text.Trim());
        _job.Uses = UsesBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        (_job.Command, _job.Name, _job.DeviceId, _job.Shell, _job.WorkingDir) = (CommandBox.Text.Trim(), NameBox.Text.Trim(), device.Id, shell, folder);
        if (_editing && _job.Name.Length == 0) _job.Name = Short(_job.Command.Split('\n')[0].Trim());
        (_job.MaxCpu, _job.MaxGpu, _job.MinFreeMemoryGb, _job.TimeoutMinutes, _job.Retries, _job.NotBefore) = (cpu, gpu, memory, limit, (int)(retries ?? 0), notBefore);
        _job.AfterJobId = ((AfterChoice)AfterBox.SelectedItem).Id;
        return _job.Conflict(device);
    }
}
