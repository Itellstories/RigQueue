using System.Windows;
using System.Windows.Controls;

namespace RigQueue.Pages;

public partial class SettingsPage : UserControl, IPage
{
    bool _loading;

    public SettingsPage() => InitializeComponent();

    public void Refresh()
    {
        var p = App.Queue.Preferences;
        _loading = true;
        (Keep.IsChecked, Failed.IsChecked, Done.IsChecked) = (p.KeepRunning, p.NotifyFailed, p.NotifyDone);
        _loading = false;
    }

    void Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var (keep, failed, done) = (Keep.IsChecked == true, Failed.IsChecked == true, Done.IsChecked == true);
        App.Queue.EditPreferences(p => (p.KeepRunning, p.NotifyFailed, p.NotifyDone) = (keep, failed, done));
    }

    void Quit(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)!).Quit();
}
