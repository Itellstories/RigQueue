using System.Windows;
using System.Windows.Controls;
using RigQueue.Core.Remote;

namespace RigQueue.Dialogs;

public sealed record WakeRow(WakeRule Rule)
{
    public string Title => $"{Rule.Name}: {WakeCommand.NameOf(Rule.App)}";
    public string Detail => $"{(Rule.Chat.Length > 0 ? $"A copy of the chat “{Rule.Chat}”" : "A new chat")} in {Rule.Folder}";
    public string RemoveName => $"Remove {Rule.Name}";
}

/// <summary>Everything here applies at once, like on the Settings page.</summary>
public partial class WakeDialog : Window
{
    public WakeDialog()
    {
        InitializeComponent();
        Limit.ItemsSource = new[] { 1, 3, 5, 10, 20 };
        Limit.SelectedItem = App.Board.WakesPerDay;
        On.IsChecked = App.Board.WakeOn;
        ShowRules();
    }

    void ShowRules()
    {
        var rules = App.Board.WakeRules();
        Rules.ItemsSource = rules.Select(r => new WakeRow(r)).ToList();
        None.Visibility = rules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnChanged(object sender, RoutedEventArgs e)
    {
        var on = On.IsChecked == true;
        if (on != App.Board.WakeOn) App.Board.WakeOn = on;
    }

    void LimitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Limit.SelectedItem is int limit && limit != App.Board.WakesPerDay) App.Board.WakesPerDay = limit;
    }

    void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = FolderBox.Text };
        if (dialog.ShowDialog(this) == true) FolderBox.Text = dialog.FolderName;
    }

    void Add(object sender, RoutedEventArgs e)
    {
        var rule = new WakeRule { Name = NameBox.Text.Trim(), App = (WakeApp)AppBox.SelectedIndex, Chat = ChatBox.Text.Trim(), Folder = FolderBox.Text.Trim() };
        Problem.Text = WakeCommand.Problem(rule) ?? "";
        Problem.Visibility = Problem.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Problem.Text.Length > 0) return;
        App.Board.SaveRule(rule);
        NameBox.Clear();
        ChatBox.Clear();
        ShowRules();
    }

    void Remove(object sender, RoutedEventArgs e)
    {
        App.Board.RemoveRule(((WakeRow)((Button)sender).DataContext).Rule.Name);
        ShowRules();
    }
}
