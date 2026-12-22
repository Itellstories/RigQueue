using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using TaskDeck.Core.Monitoring;
using TaskDeck.Core.Queue;
using TaskDeck.Dialogs;

namespace TaskDeck.Pages;

public sealed class TargetVm(string id) : Vm
{
    public string Id { get; } = id;
    public Device Device { get; private set; } = new();
    public int[] SlotChoices { get; } = Enumerable.Range(1, 16).ToArray();

    string _name = "", _detail = "", _glyph = "", _pause = "";
    int _slots = 1;
    bool _loading;
    Visibility _signIn = Visibility.Collapsed;
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string Glyph { get => _glyph; private set => Set(ref _glyph, value); }
    public string PauseLabel { get => _pause; private set => Set(ref _pause, value); }
    public Visibility SignInVisibility { get => _signIn; private set => Set(ref _signIn, value); }
    public Visibility EditVisibility => Device.Kind == DeviceKind.Ssh ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RemoveVisibility => Device.Kind == DeviceKind.ThisPc ? Visibility.Collapsed : Visibility.Visible;

    public int Slots
    {
        get => _slots;
        set
        {
            Set(ref _slots, value);
            if (!_loading) App.Queue.EditDevice(Id, d => d.Slots = value);
        }
    }

    public void Update(Device d, DeviceStatus s)
    {
        Device = d;
        _loading = true;
        Slots = d.Slots;
        _loading = false;
        Name = d.Name;
        PauseLabel = d.Paused ? "Resume" : "Pause";
        Glyph = d.Kind switch { DeviceKind.ThisPc => "\uE7F8", DeviceKind.Android => "\uE8EA", DeviceKind.Ssh => "\uE977", _ => "\uE88E" };
        SignInVisibility = d.Kind == DeviceKind.Ssh && !s.Online ? Visibility.Visible : Visibility.Collapsed;
        var parts = new List<string>();
        if (!s.Online) parts.Add(s.Message);
        else if (d.Kind == DeviceKind.ThisPc && App.Monitor.Latest is { } now)
            parts.AddRange([$"CPU {Format.Percent(now.Cpu)}", $"memory {Format.Percent(now.MemPercent)} of {Format.Bytes(now.MemTotal)}", $"on for {Format.Uptime(now.Uptime)}"]);
        else if (d.Kind == DeviceKind.Attached) parts.Add("Plugged in" + (d.SerialPort.Length > 0 ? $" on {d.SerialPort}" : ""));
        else
        {
            if (s.Cpu is { } cpu) parts.Add($"CPU {Format.Percent(cpu)}");
            if (s.MemPercent is { } mem) parts.Add($"memory {Format.Percent(mem)} of {Format.Bytes(s.MemTotal)}");
            if (s.Battery is { } battery) parts.Add($"battery {battery}%");
            if (s.Uptime is { } up) parts.Add($"on for {Format.Uptime(up)}");
            if (s.System.Length > 0) parts.Add(s.System);
        }
        Detail = string.Join(", ", parts);
    }
}

public sealed record AttachedRow(AttachedDevice Device, bool InUse)
{
    public string Name => Device.Name;
    public string Type => Device.Port is { } port ? $"{Device.Type} {port}" : Device.Type;
    public Visibility AddVisibility => InUse ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InUseVisibility => InUse ? Visibility.Visible : Visibility.Collapsed;
}

public partial class DevicesPage : UserControl, IPage
{
    readonly ObservableCollection<TargetVm> _targets = [];
    List<AttachedRow> _attached = [];

    public DevicesPage()
    {
        InitializeComponent();
        Targets.ItemsSource = _targets;
    }

    public void Refresh()
    {
        var devices = App.Queue.Devices();
        var known = _targets.ToDictionary(t => t.Id);
        var wanted = devices.Select(d =>
        {
            var vm = known.GetValueOrDefault(d.Id) ?? new TargetVm(d.Id);
            vm.Update(d, App.Watcher.Status(d));
            return vm;
        }).ToList();
        _targets.Sync(wanted);

        Notice.Text = App.Watcher.PhoneNotice ?? (App.Tools.Adb is null ? "To run jobs on an Android phone, install the Android SDK platform tools (adb) and turn on USB debugging." : "");
        Notice.Visibility = Notice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var attached = App.Watcher.Attached.Select(a => new AttachedRow(a, devices.Any(d => d.Kind == DeviceKind.Attached && d.HardwareId == a.Id))).ToList();
        if (!attached.SequenceEqual(_attached)) Attached.ItemsSource = _attached = attached;
        NoAttached.Visibility = attached.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static Device Of(object sender) => ((TargetVm)((Button)sender).DataContext).Device;

    void AddComputer(object sender, RoutedEventArgs e) => new DeviceDialog(null) { Owner = Window.GetWindow(this) }.ShowDialog();
    void Edit(object sender, RoutedEventArgs e) => new DeviceDialog(Of(sender)) { Owner = Window.GetWindow(this) }.ShowDialog();
    void Pause(object sender, RoutedEventArgs e) { var d = Of(sender); App.Queue.EditDevice(d.Id, x => x.Paused = !d.Paused); }

    void Remove(object sender, RoutedEventArgs e)
    {
        var d = Of(sender);
        if (d.Kind == DeviceKind.Android && App.Watcher.Status(d).Online) { App.Tell($"{d.Name} comes back by itself while it's plugged in. Unplug it first, or use Pause."); return; }
        if (App.Queue.RemoveDevice(d.Id) is { } problem) App.Tell(problem);
    }

    void UseAttached(object sender, RoutedEventArgs e)
    {
        var a = ((AttachedRow)((Button)sender).DataContext).Device;
        App.Queue.SaveDevice(new Device { Kind = DeviceKind.Attached, Name = a.Name, HardwareId = a.Id, SerialPort = a.Port ?? "" });
        App.Watcher.Refresh();
    }

    /// <summary>
    /// Opens a visible window where the person confirms the computer's identity and types its password themselves.
    /// Task Deck never sees the password; afterwards it connects with the key.
    /// </summary>
    void SignIn(object sender, RoutedEventArgs e)
    {
        var d = Of(sender);
        if (Launching.CheckSsh(d) is { } problem) { App.Tell(problem); return; }
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        var script = $$"""
            $target = {{Q(Launching.SshTarget(d))}}; $port = '{{d.Port}}'; $custom = {{Q(d.KeyFile.Trim())}}
            Write-Host "Setting up sign-in to $target" -ForegroundColor Cyan
            Write-Host "Task Deck signs in with a key instead of a password. This adds your public key to that computer.`n"
            $key = if ($custom) { $custom } else { Join-Path $HOME '.ssh\id_ed25519' }
            if (-not (Test-Path $key)) {
              Write-Host "You don't have a key yet, so one is made now. Leave the passphrase empty, or Task Deck can't use it unattended.`n"
              New-Item -ItemType Directory -Force (Split-Path $key) | Out-Null
              ssh-keygen -t ed25519 -f $key
            }
            if (Test-Path "$key.pub") {
              Write-Host "`nIf asked, check that the fingerprint matches, type yes, then enter your password for that computer.`n"
              $kind = ssh -p $port -- $target 'uname -s'
              $pub = (Get-Content "$key.pub" -Raw).Trim()
              if ($kind) { "$pub" | ssh -p $port -- $target 'umask 077; mkdir -p ~/.ssh; tr -d ''\r'' >> ~/.ssh/authorized_keys' }
              else {
                Write-Host "`nThat looks like a Windows computer. Add this line to C:\ProgramData\ssh\administrators_authorized_keys there"
                Write-Host "(or to .ssh\authorized_keys in your user folder if your account isn't an administrator):`n`n$pub`n"
              }
            }
            Write-Host "`nDone. You can close this window; Task Deck tries again by itself." -ForegroundColor Cyan
            """;
        App.Try("open the sign-in window", () =>
        {
            var window = Process.Start(new ProcessStartInfo("powershell.exe", "-NoLogo -NoProfile -NoExit -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script))) { UseShellExecute = true });
            if (window is null) return;
            window.EnableRaisingEvents = true;
            window.Exited += (_, _) => App.Watcher.Refresh(d.Id);
        });
    }
}
