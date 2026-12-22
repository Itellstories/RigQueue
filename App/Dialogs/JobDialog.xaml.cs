using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using TaskDeck.Core.Queue;

namespace TaskDeck.Dialogs;

public partial class JobDialog : Window
{
    sealed record ShellChoice(string Label, ShellKind Kind);
    sealed record AfterChoice(string Name, Guid? Id);

    static string _lastDevice = Device.ThisPcId, _lastFolder = "";
    static ShellKind _lastShell = ShellKind.Cmd;

    readonly Job _job;
    readonly bool _editing;

    /// <param name="source">The job to edit or copy; null for a new one.</param>
    public JobDialog(Job? source, bool copy)
    {
        InitializeComponent();
        _editing = source is not null && !copy;
        _job = source?.Clone() ?? new Job { DeviceId = _lastDevice, WorkingDir = _lastFolder, Shell = _lastShell };
        if (copy) _job = new Job
        {
            Name = _job.Name, Command = _job.Command, Shell = _job.Shell, WorkingDir = _job.WorkingDir, DeviceId = _job.DeviceId, MaxCpu = _job.MaxCpu,
            MaxGpu = _job.MaxGpu, MinFreeMemoryGb = _job.MinFreeMemoryGb, TimeoutMinutes = _job.TimeoutMinutes, Retries = _job.Retries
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
        RetryBox.Text = _job.Retries > 0 ? _job.Retries.ToString() : "";
        if (_job.NotBefore is { } at) { DateBox.SelectedDate = at.Date; TimeBox.Text = at.ToString("t"); }
        When.IsExpanded = _job.AfterJobId is not null || _job.NotBefore is not null || _job.MaxCpu is not null || _job.MaxGpu is not null || _job.MinFreeMemoryGb is not null;
        Trouble.IsExpanded = _job.TimeoutMinutes is not null || _job.Retries > 0;

        var devices = App.Queue.Devices();
        DeviceBox.ItemsSource = devices;
        DeviceBox.SelectedItem = devices.Find(d => d.Id == _job.DeviceId) ?? devices[0];
        Loaded += (_, _) => CommandBox.Focus();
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
            DeviceKind.Attached => $"The command runs on this PC while it has {d.Name} to itself. It can read the device's id from TASKDECK_DEVICE_ID{(d.SerialPort.Length > 0 ? " and its port from TASKDECK_PORT" : "")}.",
            DeviceKind.Android => "Commands on this PC get this phone in ANDROID_SERIAL, so adb and Gradle pick it by themselves.",
            DeviceKind.Ssh => "The folder is a path on that computer.",
            _ => ""
        };
        DeviceHint.Visibility = DeviceHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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
                    var j = _job.Clone();
                    (j.Id, j.Command, j.Name) = (Guid.NewGuid(), line, _job.Name.Length > 0 ? $"{_job.Name}: {Short(line)}" : Short(line));
                    return j;
                }));
            else
            {
                if (_job.Name.Length == 0) _job.Name = Short(lines[0]);
                App.Queue.Add([_job]);
            }
            (_lastDevice, _lastFolder, _lastShell) = (_job.DeviceId, _job.WorkingDir, _job.Shell);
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

        double? cpu = null, gpu = null, memory = null, limit = null, retries = null;
        foreach (var (box, name, min, max, set) in new (TextBox, string, double, double, Action<double?>)[]
        {
            (CpuBox, "CPU below", 1, 100, v => cpu = v), (GpuBox, "GPU below", 1, 100, v => gpu = v), (MemoryBox, "Free memory", 0.1, 4096, v => memory = v),
            (LimitBox, "Stop after", 0.1, 100000, v => limit = v), (RetryBox, "Try again", 0, 100, v => retries = v)
        })
        {
            var text = box.Text.Trim();
            if (text.Length == 0) { set(null); continue; }
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) || value < min || value > max) { When.IsExpanded |= box != LimitBox && box != RetryBox; Trouble.IsExpanded |= box == LimitBox || box == RetryBox; box.Focus(); return $"{name} must be a number from {min} to {max}."; }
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

        (_job.Command, _job.Name, _job.DeviceId, _job.Shell, _job.WorkingDir) = (CommandBox.Text.Trim(), NameBox.Text.Trim(), device.Id, shell, folder);
        if (_editing && _job.Name.Length == 0) _job.Name = Short(_job.Command.Split('\n')[0].Trim());
        (_job.MaxCpu, _job.MaxGpu, _job.MinFreeMemoryGb, _job.TimeoutMinutes, _job.Retries, _job.NotBefore) = (cpu, gpu, memory, limit, (int)(retries ?? 0), notBefore);
        _job.AfterJobId = ((AfterChoice)AfterBox.SelectedItem).Id;
        return null;
    }
}
