using System.Windows;
using System.Windows.Media;
using RigQueue.Core.Monitoring;
using RigQueue.Pages;

namespace RigQueue.Dialogs;

public sealed class SuggestionVm(EndSuggestion item)
{
    public EndSuggestion Item { get; } = item;
    public bool Chosen { get; set; } = item.Safe;
    public string Name { get; } = item.Name + (item.Processes.Count > 1 ? $" ({item.Processes.Count} processes)" : "");
    public string Memory { get; } = Format.Bytes(item.Reserved);
    public string Reason { get; } = item.Reason;
    public string Path { get; } = item.Processes[0].Path;
    public string Facts { get; } = $"Quiet for {(item.Idle.TotalHours >= 1 ? "" : "at least ")}{Format.Uptime(item.Idle)}. Started {DateTime.FromFileTime(item.Processes.Min(p => p.CreateTime)):ddd d MMM, HH:mm}.";
    public string Command { get; } = item.Arguments;
    public string FullCommand { get; } = item.Detail;
    public Visibility CommandVisibility { get; } = item.Safe || item.Arguments.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public ImageSource? Icon { get; } = Icons.Get(item.Processes[0].Path);
}

public partial class SuggestionsDialog : Window
{
    readonly List<SuggestionVm> _items;

    public SuggestionsDialog(List<EndSuggestion> suggestions)
    {
        InitializeComponent();
        _items = suggestions.Select(s => new SuggestionVm(s)).ToList();
        SafeList.ItemsSource = _items.Where(i => i.Item.Safe).ToList();
        CheckList.ItemsSource = _items.Where(i => !i.Item.Safe).ToList();
        SafePanel.Visibility = _items.Any(i => i.Item.Safe) ? Visibility.Visible : Visibility.Collapsed;
        CheckPanel.Visibility = _items.Any(i => !i.Item.Safe) ? Visibility.Visible : Visibility.Collapsed;
        var minutes = (int)EndSuggestions.QuietFor.TotalMinutes;
        Intro.Text = _items.Count > 0
            ? $"These run in the background and have been quiet for at least {minutes} minutes. Programs with a window, running jobs, Windows, security software and drivers are left out. The sizes are what each has reserved. The Processes page can show less, because Windows moves idle programs out of memory when it runs short."
            : $"Nothing to suggest. RigQueue only suggests background programs it has seen do nothing for {minutes} minutes, so look again later if it has just started.";
        if (_items.Count == 0) { Note.Visibility = Visibility.Collapsed; EndButton.Visibility = Visibility.Collapsed; }
        Count();
    }

    void Counted(object sender, RoutedEventArgs e) => Count();

    void Count()
    {
        var chosen = _items.Where(i => i.Chosen).ToList();
        EndButton.IsEnabled = chosen.Count > 0;
        EndButton.Content = chosen.Count == 0 ? "End selected" : $"End selected, {Format.Bytes(chosen.Sum(i => (double)i.Item.Reserved))}";
    }

    void End(object sender, RoutedEventArgs e)
    {
        // The list may have been open for a while: anything that got busy or opened a window since then is left alone.
        var still = EndSuggestions.Find(App.Monitor.Processes, App.Queue.JobByProcess()).SelectMany(s => s.Processes).Select(p => p.Key).ToHashSet();
        var alive = App.Monitor.Processes.Select(p => p.Key).ToHashSet();
        var skipped = new List<string>();
        foreach (var item in _items.Where(i => i.Chosen))
        {
            var targets = item.Item.Processes.Where(p => alive.Contains(p.Key)).ToList();
            if (targets.Any(p => !still.Contains(p.Key))) { skipped.Add(item.Item.Name); continue; }
            App.Try($"end {item.Item.Name}", () => ProcessesPage.EndAll(targets));
        }
        if (skipped.Count > 0) App.Tell($"Left running, because it's in use again: {string.Join(", ", skipped)}.");
        DialogResult = true;
    }
}
