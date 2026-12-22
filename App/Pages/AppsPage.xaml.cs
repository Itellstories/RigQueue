using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TaskDeck.Core.Queue;
using TaskDeck.Core.Remote;

namespace TaskDeck.Pages;

public sealed class AppRow(string name) : Vm
{
    public string Name { get; } = name;
    string _detail = "";
    bool _trusted;
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public bool Trusted { get => _trusted; set => Set(ref _trusted, value); }
}

public sealed record AppSetup(string Name, string How, string Text) { public string CopyName => $"Copy for {Name}"; }

public partial class AppsPage : UserControl, IPage
{
    readonly ObservableCollection<AppRow> _apps = [];

    public AppsPage()
    {
        InitializeComponent();
        Known.ItemsSource = _apps;

        var deck = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "deck.exe");
        if (!File.Exists(deck))
        {
            Missing.Text = "deck.exe isn't in the same folder as TaskDeck.exe. Both come in the download, and AI apps need it to connect. Put them in one folder first.";
            Missing.Visibility = Visibility.Visible;
        }
        // Only needed when this window was opened on a queue other than the usual one.
        string[] data = App.DataDir.Equals(DeckLink.DefaultDataDir, StringComparison.OrdinalIgnoreCase) ? [] : ["--data", App.DataDir];
        string[] mcp = ["mcp", .. data];
        string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        string Quote(string s) => s.Contains('\'') ? Json(s) : $"'{s}'"; // TOML takes a path in single quotes as it is
        var extra = string.Concat(data.Select(a => " " + Launching.Arg(a)));

        Setups.ItemsSource = new AppSetup[]
        {
            new("Claude Code", "Run this once in a terminal.", $"claude mcp add --scope user task-deck -- \"{deck}\" mcp{extra}"),
            new("Claude desktop app", "In Settings, Developer, Edit Config, add this to the file. If it already has an mcpServers part, put the task-deck line inside that. Then restart Claude.",
                $"{{\n  \"mcpServers\": {{\n    \"task-deck\": {{ \"command\": {Json(deck)}, \"args\": {Json(mcp)} }}\n  }}\n}}"),
            new("Codex", @"Add this to the end of %USERPROFILE%\.codex\config.toml, then restart Codex.", $"[mcp_servers.task-deck]\ncommand = {Quote(deck)}\nargs = [{string.Join(", ", mcp.Select(Quote))}]"),
            new("Terminals, scripts and other AI apps", "Try this in PowerShell. Other apps that support MCP need the same program with the argument mcp.", $"& \"{deck}\"{extra} add \"echo hello\"")
        };
    }

    public void Refresh()
    {
        Access.IsChecked = App.Queue.OutsideAccess;
        var known = _apps.ToDictionary(a => a.Name);
        var jobs = App.Queue.Jobs();
        _apps.Sync(App.Queue.OutsideApps().OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).Select(a =>
        {
            var row = known.GetValueOrDefault(a.Name) ?? new AppRow(a.Name);
            var count = jobs.Count(j => j.AddedBy.Equals(a.Name, StringComparison.OrdinalIgnoreCase));
            row.Detail = $"Last used the queue {(a.LastSeen.Date == DateTime.Today ? $"at {a.LastSeen:t}" : $"on {a.LastSeen:d MMM}")}{(count == 0 ? "" : count == 1 ? ", 1 job in the list" : $", {count} jobs in the list")}";
            row.Trusted = a.RunsWithoutAsking;
            return row;
        }).ToList());
        NoneYet.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // These follow Checked and Unchecked, not Click, because assistive tools change a check box without clicking it.
    // They also fire when a refresh sets the box, so do nothing when it already matches.
    void AccessChanged(object sender, RoutedEventArgs e)
    {
        var on = Access.IsChecked == true;
        if (on != App.Queue.OutsideAccess) App.Queue.OutsideAccess = on;
    }

    void TrustChanged(object sender, RoutedEventArgs e)
    {
        var box = (CheckBox)sender;
        var on = box.IsChecked == true;
        if (box.DataContext is not AppRow row || on == App.Queue.RunsWithoutAsking(row.Name)) return;
        Dispatcher.BeginInvoke(() => Trust(box, row, on)); // a question asked from inside this event would hang the assistive tool that caused it
    }

    static void Trust(CheckBox box, AppRow row, bool on)
    {
        if (on && !App.Ask($"Let {row.Name} run commands without asking you?\n\nIt will be able to run anything on this PC and your devices, and to stop or repeat any job. Jobs that are already waiting still need your approval."))
        {
            box.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
            return;
        }
        App.Queue.SetRunsWithoutAsking(row.Name, on);
        row.Trusted = on;
    }

    void Forget(object sender, RoutedEventArgs e) => App.Queue.ForgetApp(((AppRow)((Button)sender).DataContext).Name);

    void Copy(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        try { Clipboard.SetText(((AppSetup)button.DataContext).Text); }
        catch (System.Runtime.InteropServices.ExternalException) { App.Tell("Another program is using the clipboard. Try again."); return; }
        button.Content = "Copied";
        var back = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        back.Tick += (_, _) => { back.Stop(); button.Content = "Copy"; };
        back.Start();
    }
}
