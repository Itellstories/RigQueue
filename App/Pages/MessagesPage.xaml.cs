using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RigQueue.Core.Remote;
using RigQueue.Dialogs;

namespace RigQueue.Pages;

public sealed record MessageRow(Message Message, string Quote)
{
    public string From => Message.FromPerson ? "You" : Message.Project.Length > 0 ? $"{Message.Project} ({Message.From})" : Message.From;
    public string ForWhom => $"  to {(Message.To.Length == 0 ? "everyone" : Message.To == MessageBoard.Person ? "you" : Message.To)}";
    public string Who => From + ForWhom;
    public string Text => Message.Text;
    public string Time => Message.Time.Date == DateTime.Today ? $"{Message.Time:t}" : $"{Message.Time:d MMM}, {Message.Time:t}";
    public Visibility QuoteVisibility => Quote.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string ReplyName => $"Reply to {From}, {Time}";
    public string DeleteName => $"Delete message from {From}, {Time}";
}

public partial class MessagesPage : UserControl, IPage
{
    const string Everyone = "Everyone";
    Message? _answering;
    string _shown = "?";

    public MessagesPage()
    {
        InitializeComponent();
        To.Text = Everyone;
        To.DropDownOpened += (_, _) => FillNames();
        FillNames();
    }

    public void Refresh()
    {
        var on = App.Board.WakeOn && App.Board.WakeRules().Count > 0;
        WakeButton.Content = on ? $"Starting apps: on, {App.Board.WakesToday} of {App.Board.WakesPerDay} today" : "Starting apps: off";
        var messages = App.Board.Messages();
        // The page is refreshed twice a second, so leave the list alone unless something in it changed.
        var now = $"{DateTime.Today:d} {string.Join(' ', messages.Select(m => m.Id))}";
        if (now != _shown)
        {
            var atEnd = _shown == "?" || Scroll.VerticalOffset >= Scroll.ScrollableHeight - 4;
            _shown = now;
            var byId = messages.ToDictionary(m => m.Id);
            List.ItemsSource = messages.Select(m => new MessageRow(m, m.ReplyTo is not { } id ? "" : byId.TryGetValue(id, out var first) ? OneLine(first.Text) : "A deleted message")).ToList();
            Empty.Visibility = messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ClearButton.IsEnabled = messages.Count > 0;
            if (atEnd) { Scroll.UpdateLayout(); Scroll.ScrollToEnd(); }
        }
        if (Window.GetWindow(this) is { IsActive: true }) App.Board.MarkSeen();
    }

    static string OneLine(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    void FillNames()
    {
        var chosen = To.Text;
        To.ItemsSource = new[] { Everyone }.Concat(App.Board.WakeRules().Select(r => r.Name).Concat(App.Board.Messages().Select(m => m.Project)).Concat(App.Queue.Jobs().Select(j => j.Group)).Concat(App.Queue.OutsideApps().Select(a => a.Name))
            .Where(n => n.Length > 0 && n != MessageBoard.WakeGroup).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)).ToList();
        To.Text = chosen;
    }

    void DraftChanged(object sender, TextChangedEventArgs e) => SendButton.IsEnabled = Draft.Text.Trim().Length > 0;

    void DraftKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control || !SendButton.IsEnabled) return;
        e.Handled = true;
        Send(sender, e);
    }

    void Send(object sender, RoutedEventArgs e)
    {
        var to = To.Text.Trim();
        try
        {
            var (m, wake) = App.Board.Post(new Message { FromPerson = true, To = to.Equals(Everyone, StringComparison.OrdinalIgnoreCase) ? "" : to, ReplyTo = _answering?.Id, Text = Draft.Text.ReplaceLineEndings("\n").Trim() });
            Result.Text = wake ?? $"Sent. {(m.To.Length == 0 ? "Each app sees" : $"{m.To} sees")} it the next time it uses RigQueue.";
        }
        catch (RigException x) { Result.Text = x.Message; Result.Visibility = Visibility.Visible; return; }
        Result.Visibility = Visibility.Visible;
        Draft.Clear();
        Answer(null);
        Refresh();
        Scroll.UpdateLayout();
        Scroll.ScrollToEnd();
    }

    void Reply(object sender, RoutedEventArgs e)
    {
        Answer(((MessageRow)((FrameworkElement)sender).DataContext).Message);
        Draft.Focus();
    }

    void CancelReply(object sender, RoutedEventArgs e) => Answer(null);

    void Answer(Message? message)
    {
        _answering = message;
        ReplyBar.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        if (message is null) return;
        ReplyText.Text = "Replying to: " + OneLine(message.Text);
        To.Text = message.FromPerson ? message.To.Length > 0 ? message.To : Everyone : message.Project.Length > 0 ? message.Project : message.From;
    }

    void Delete(object sender, RoutedEventArgs e)
    {
        var id = ((MessageRow)((FrameworkElement)sender).DataContext).Message.Id;
        if (_answering?.Id == id) Answer(null);
        App.Board.Delete(id);
    }

    void Clear(object sender, RoutedEventArgs e)
    {
        if (!App.Ask("Delete all messages? Apps that haven't read them yet won't see them.")) return;
        Answer(null);
        App.Board.Clear();
    }

    void CopyText(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(((MessageRow)((FrameworkElement)sender).DataContext).Text); }
        catch (System.Runtime.InteropServices.ExternalException) { App.Tell("Another program is using the clipboard. Try again."); }
    }

    void Wake(object sender, RoutedEventArgs e)
    {
        new WakeDialog { Owner = Window.GetWindow(this) }.ShowDialog();
        Refresh();
    }
}
