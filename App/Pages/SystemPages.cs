using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using RigQueue.Core.Monitoring;

namespace RigQueue.Pages;

/// <summary>Shared layout of the plain list pages: a title, a few controls on the right and a table.</summary>
public abstract class ListPage : UserControl, IPage
{
    protected readonly DataGrid Table = new();
    protected readonly StackPanel Tools = new() { Orientation = Orientation.Horizontal };
    protected readonly TextBlock Note = new();
    DateTime _loaded;

    protected ListPage(string title)
    {
        Style Named(string key) => (Style)Application.Current.FindResource(key);
        Table.Style = Named("Table");
        Table.SelectionMode = DataGridSelectionMode.Single;
        System.Windows.Automation.AutomationProperties.SetName(Table, title);
        Note.Style = Named("Dim");
        Note.VerticalAlignment = VerticalAlignment.Bottom;
        Note.Margin = new Thickness(12, 0, 0, 4);
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10), LastChildFill = false };
        DockPanel.SetDock(Tools, Dock.Right);
        DockPanel.SetDock(top, Dock.Top);
        top.Children.Add(Tools);
        top.Children.Add(new TextBlock { Text = title, Style = Named("Title") });
        top.Children.Add(Note);
        Content = new DockPanel { Children = { top, Table } };
    }

    protected void Column(string header, string path, double width, bool star = false, bool number = false) => Table.Columns.Add(new DataGridTextColumn
    {
        Header = header, Binding = new Binding(path), SortMemberPath = path, Width = star ? new DataGridLength(width, DataGridLengthUnitType.Star) : new DataGridLength(width),
        ElementStyle = (Style)Application.Current.FindResource(number ? "NumberCell" : "TextCell"),
        HeaderStyle = (Style)Application.Current.FindResource(number ? "HeaderRight" : "HeaderCell")
    });

    protected Button Command(string label, Action action)
    {
        var b = new Button { Content = label, Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
        b.Click += (_, _) => action();
        Tools.Children.Add(b);
        return b;
    }

    /// <summary>How often the list is read again while it is on screen.</summary>
    protected virtual TimeSpan Every => TimeSpan.FromSeconds(3);
    protected abstract void Load();
    protected void Reload() { _loaded = default; Refresh(); }

    public void Refresh()
    {
        if (DateTime.UtcNow - _loaded < Every) return;
        _loaded = DateTime.UtcNow;
        Load();
    }
}

public sealed class ServicesPage : ListPage
{
    readonly TextBox _search = new() { Width = 210, ToolTip = "Name or description" };
    readonly Button _start, _stop;
    List<ServiceItem> _all = [];
    bool _busy;

    public ServicesPage() : base("Services")
    {
        System.Windows.Automation.AutomationProperties.SetName(_search, "Find a service");
        Tools.Children.Add(new TextBlock { Text = "Find", Style = (Style)Application.Current.FindResource("Dim"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        Tools.Children.Add(_search);
        _search.TextChanged += (_, _) => Show();
        _start = Command("Start", () => Act("start", WindowsServices.Start));
        _stop = Command("Stop", () => Act("stop", WindowsServices.Stop));
        Column("Description", nameof(ServiceItem.DisplayName), 1.6, star: true);
        Column("Name", nameof(ServiceItem.Name), 1, star: true);
        Column("Status", nameof(ServiceItem.Status), 100);
        Column("Starts", nameof(ServiceItem.StartType), 150);
        Column("PID", nameof(ServiceItem.Pid), 80, number: true);
        ((DataGridTextColumn)Table.Columns[^1]).Binding = new Binding(nameof(ServiceItem.Pid)) { StringFormat = "#;;#" }; // blank when it isn't running
        Table.SelectionChanged += (_, _) => Buttons();
    }

    void Buttons()
    {
        var status = (Table.SelectedItem as ServiceItem)?.Status;
        _start.IsEnabled = status == "Stopped";
        _stop.IsEnabled = status == "Running";
    }

    void Act(string verb, Action<string> action)
    {
        if (Table.SelectedItem is not ServiceItem s) return;
        if (verb == "stop" && !App.Ask($"Stop {s.DisplayName}? Programs and Windows features that use it may stop working until it's started again.")) return;
        if (App.Try($"{verb} {s.DisplayName}", () => action(s.Name))) Reload();
    }

    protected override async void Load()
    {
        if (_busy) return;
        _busy = true;
        try { _all = await Task.Run(WindowsServices.List); Show(); }
        catch (System.ComponentModel.Win32Exception e) { Note.Text = "Services can't be read: " + e.Message; }
        finally { _busy = false; }
    }

    void Show()
    {
        var text = _search.Text.Trim();
        var list = _all.Where(s => text.Length == 0 || s.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || s.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        Note.Text = $"{list.Count(s => s.Status == "Running")} running of {list.Count}";
        if (Table.ItemsSource is List<ServiceItem> old && old.SequenceEqual(list)) return; // nothing changed: keep scrolling and sorting as they are
        var selected = (Table.SelectedItem as ServiceItem)?.Name;
        var sort = Table.Items.SortDescriptions.ToList();
        var arrows = Table.Columns.Select(c => c.SortDirection).ToList();
        Table.ItemsSource = list;
        foreach (var s in sort) Table.Items.SortDescriptions.Add(s);
        for (var i = 0; i < arrows.Count; i++) Table.Columns[i].SortDirection = arrows[i];
        Table.SelectedItem = list.Find(s => s.Name == selected);
        Buttons();
    }
}

public sealed class StartupPage : ListPage
{
    sealed record Row(StartupItem Item)
    {
        public string Name => Item.Name;
        public string Status => Item.Enabled ? "On" : "Off";
        public string Source => Item.Source;
        public string Command => Item.Command;
    }

    readonly Button _toggle;
    protected override TimeSpan Every => TimeSpan.FromSeconds(5);

    public StartupPage() : base("Startup apps")
    {
        _toggle = Command("Turn off", Toggle);
        Column("Name", nameof(Row.Name), 1, star: true);
        Column("At sign-in", nameof(Row.Status), 90);
        Column("Set in", nameof(Row.Source), 180);
        Column("Command", nameof(Row.Command), 1.8, star: true);
        Table.SelectionChanged += (_, _) => Buttons();
    }

    void Buttons()
    {
        _toggle.IsEnabled = Table.SelectedItem is Row;
        _toggle.Content = Table.SelectedItem is Row { Item.Enabled: false } ? "Turn on" : "Turn off";
    }

    void Toggle()
    {
        if (Table.SelectedItem is not Row row) return;
        if (App.Try($"change whether {row.Name} starts for everyone on this PC", () => StartupApps.SetEnabled(row.Item, !row.Item.Enabled))) Reload();
    }

    protected override void Load()
    {
        var rows = StartupApps.List().Select(i => new Row(i)).ToList();
        Note.Text = $"{rows.Count(r => r.Item.Enabled)} on of {rows.Count}";
        if (Table.ItemsSource is List<Row> old && old.SequenceEqual(rows)) return;
        var selected = (Table.SelectedItem as Row)?.Item;
        Table.ItemsSource = rows;
        Table.SelectedItem = rows.Find(r => r.Name == selected?.Name && r.Source == selected.Source);
        Buttons();
    }
}

public sealed class UsersPage : ListPage
{
    sealed record Row(string User, string State, int Processes, string Cpu, string Memory, string Io, string Gpu);

    protected override TimeSpan Every => TimeSpan.FromSeconds(1);

    public UsersPage() : base("Users")
    {
        Column("User", nameof(Row.User), 1, star: true);
        Column("Session", nameof(Row.State), 130);
        foreach (var (header, path) in new[] { ("Processes", nameof(Row.Processes)), ("CPU", nameof(Row.Cpu)), ("Memory", nameof(Row.Memory)), ("Read, write", nameof(Row.Io)), ("GPU", nameof(Row.Gpu)) }) Column(header, path, 110, number: true);
        Table.CanUserSortColumns = false;
    }

    protected override void Load()
    {
        var processes = App.Monitor.Processes;
        Row Total(string name, string state, List<ProcessSample> mine) => new(name, state, mine.Count, Format.Percent(mine.Sum(p => p.Cpu)),
            Format.Bytes(mine.Sum(p => (double)p.Memory)), Format.Rate(mine.Sum(p => p.IoBps)), Format.Percent(Math.Min(100, mine.Sum(p => p.Gpu))));
        var sessions = UserSessions.List();
        var rows = sessions.Select(s => Total(s.User, s.State, processes.Where(p => p.SessionId == s.Id).ToList())).ToList();
        rows.Add(Total("Windows itself", "Background", processes.Where(p => sessions.All(s => s.Id != p.SessionId)).ToList()));
        Table.ItemsSource = rows;
    }
}
