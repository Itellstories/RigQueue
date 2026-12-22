using System.Windows;
using TaskDeck.Core.Queue;

namespace TaskDeck.Dialogs;

public partial class DeviceDialog : Window
{
    readonly Device _device;

    public DeviceDialog(Device? device)
    {
        InitializeComponent();
        _device = device?.Clone() ?? new Device { Kind = DeviceKind.Ssh };
        if (device is not null) { Title = "Edit computer"; SaveButton.Content = "Save changes"; Intro.Visibility = Visibility.Collapsed; }
        (NameBox.Text, HostBox.Text, UserBox.Text, PortBox.Text, KeyBox.Text) = (_device.Name, _device.Host, _device.User, _device.Port.ToString(), _device.KeyFile);
        Loaded += (_, _) => NameBox.Focus();
    }

    void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh") };
        if (dialog.ShowDialog(this) == true) KeyBox.Text = dialog.FileName;
    }

    void Save(object sender, RoutedEventArgs e)
    {
        var old = (_device.Host, _device.User, _device.Port);
        (_device.Host, _device.User, _device.KeyFile) = (HostBox.Text.Trim(), UserBox.Text.Trim(), KeyBox.Text.Trim());
        _device.Port = int.TryParse(PortBox.Text.Trim(), out var port) ? port : 0;
        _device.Name = NameBox.Text.Trim().Length > 0 ? NameBox.Text.Trim() : _device.Host;
        if (Launching.CheckSsh(_device) is { } problem) { Problem.Text = problem; Problem.Visibility = Visibility.Visible; return; }
        if (old != (_device.Host, _device.User, _device.Port)) _device.Os = RemoteOs.Unknown; // may be a different computer now
        App.Queue.SaveDevice(_device);
        App.Watcher.Refresh(_device.Id);
        DialogResult = true;
    }
}
