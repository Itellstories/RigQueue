using System.Text.Json;
using System.Text.Json.Serialization;
using RigQueue.Core.Queue;

namespace RigQueue.Core.Remote;

public sealed class Message
{
    public int Id { get; set; }
    public DateTime Time { get; set; } = DateTime.Now;
    /// <summary>The app that wrote it. Apps name themselves.</summary>
    public string From { get; set; } = "";
    /// <summary>Written in the window. No program can set this.</summary>
    public bool FromPerson { get; set; }
    /// <summary>Tells two open chats of the same app apart.</summary>
    public string Session { get; set; } = "";
    /// <summary>The project the writer works on, which is also the name others answer to.</summary>
    public string Project { get; set; } = "";
    /// <summary>A project or an app; empty for everyone.</summary>
    public string To { get; set; } = "";
    public int? ReplyTo { get; set; }
    public string Text { get; set; } = "";

    public Message Clone() => (Message)MemberwiseClone();
}

/// <summary>Who to start when a message for this name arrives.</summary>
public sealed class WakeRule
{
    public string Name { get; set; } = "";
    public WakeApp App { get; set; }
    /// <summary>Name or id of the chat to go on from, in a copy; empty starts a new one.</summary>
    public string Chat { get; set; } = "";
    public string Folder { get; set; } = "";

    public WakeRule Clone() => (WakeRule)MemberwiseClone();
}

public sealed class BoardState
{
    public int LastId { get; set; }
    /// <summary>The newest message the person has had on screen.</summary>
    public int SeenId { get; set; }
    public List<Message> Messages { get; set; } = [];
    /// <summary>Off, because each start uses some of the person's plan.</summary>
    public bool WakeOn { get; set; }
    public int WakesPerDay { get; set; } = 5;
    public List<WakeRule> WakeRules { get; set; } = [];
    public List<DateTime> Wakes { get; set; } = [];
}

/// <summary>
/// Messages that AI apps leave for each other, and the person for them. An app sees them when it next uses RigQueue. If the
/// person has set that up, a message can also start the app it is for, as a job in the queue and only so many times a day.
/// </summary>
public sealed class MessageBoard
{
    public const string Person = "the person using this PC", WakeGroup = "Messages";
    public const int MaxText = 4000;
    const int Keep = 500, PerHour = 60;

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    readonly object _lock = new();
    readonly BoardState _state = new();
    readonly QueueEngine _queue;
    readonly Func<WakeRule, string> _command;
    readonly string _file;

    /// <summary>Raised after anything changes, on whichever thread changed it.</summary>
    public event Action? Changed;

    /// <param name="command">Builds the PowerShell command that starts an app; it may throw a <see cref="RigException"/>.</param>
    public MessageBoard(string dataDir, QueueEngine queue, Func<WakeRule, string> command)
    {
        (_queue, _command, _file) = (queue, command, Path.Combine(dataDir, "messages.json"));
        if (!File.Exists(_file)) return;
        try { _state = JsonSerializer.Deserialize<BoardState>(File.ReadAllText(_file), Json) ?? _state; }
        catch (Exception e) when (e is JsonException or NotSupportedException) { File.Move(_file, $"{_file}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}"); }
    }

    static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    // ---- reading ----

    public List<Message> Messages() { lock (_lock) return _state.Messages.Select(m => m.Clone()).ToList(); }
    public int Unseen { get { lock (_lock) return _state.Messages.Count(m => m.Id > _state.SeenId && !m.FromPerson); } }
    public bool WakeOn { get { lock (_lock) return _state.WakeOn; } set => Change(() => _state.WakeOn = value); }
    public int WakesPerDay { get { lock (_lock) return _state.WakesPerDay; } set => Change(() => _state.WakesPerDay = value); }
    public List<WakeRule> WakeRules() { lock (_lock) return _state.WakeRules.Select(r => r.Clone()).ToList(); }
    public int WakesToday { get { lock (_lock) return RecentWakes(); } }

    /// <summary>Whether a message is for this project or app. One for everyone is.</summary>
    public static bool IsFor(Message m, string project, string app) => m.To.Length == 0 || project.Length > 0 && Same(m.To, project) || Same(m.To, app);

    public static bool IsBy(Message m, string session, string project) => !m.FromPerson && session.Length > 0 && m.Session == session && Same(m.Project, project);

    /// <summary>Messages from others that came in after the given one, oldest first. Leaves out those older than three days.</summary>
    public List<Message> New(string project, string app, string session, int after)
    {
        var oldest = DateTime.Now.AddDays(-3);
        lock (_lock) return _state.Messages.Where(m => m.Id > after && m.Time > oldest && IsFor(m, project, app) && !IsBy(m, session, project)).Select(m => m.Clone()).ToList();
    }

    // ---- changing ----

    void Change(Action action)
    {
        lock (_lock) { action(); Save(); }
        Changed?.Invoke();
    }

    /// <summary>Adds a message. Returns it as it was kept, and what happened to the app it is for, if anything.</summary>
    public (Message Message, string? Wake) Post(Message draft)
    {
        var m = draft.Clone();
        string? wake = null;
        Change(() =>
        {
            if (m.Text.Trim().Length == 0) throw new RigException("text is missing. Give the message.");
            if (m.Text.Length > MaxText) throw new RigException($"A message can have at most {MaxText} characters. Save the rest in a file and give its full path.");
            if (m.ReplyTo is { } id)
            {
                var first = _state.Messages.Find(x => x.Id == id) ?? throw new RigException($"There is no message {id}. It may have been deleted.");
                if (m.To.Length == 0) m.To = first.FromPerson ? Person : first.Project.Length > 0 ? first.Project : first.From;
            }
            // Two apps that keep answering each other would otherwise go on until a plan runs out.
            if (!m.FromPerson && _state.Messages.Count(x => !x.FromPerson && x.Time > DateTime.Now.AddHours(-1)) >= PerHour)
                throw new RigException($"Apps can leave at most {PerHour} messages an hour. Stop here and tell the person what you wanted to say.");
            (m.Id, m.Time) = (++_state.LastId, DateTime.Now);
            _state.Messages.Add(m);
            _state.Messages.RemoveAll(x => x.Time < DateTime.Now.AddDays(-30));
            if (_state.Messages.Count > Keep) _state.Messages.RemoveRange(0, _state.Messages.Count - Keep);
            wake = Wake(m);
        });
        return (m.Clone(), wake);
    }

    public void Delete(int id) => Change(() => _state.Messages.RemoveAll(m => m.Id == id));
    public void Clear() => Change(() => _state.Messages.Clear());
    public void MarkSeen() { lock (_lock) if (_state.SeenId == _state.LastId) return; Change(() => _state.SeenId = _state.LastId); }

    /// <summary>Adds a rule, or replaces the one with the same name.</summary>
    public void SaveRule(WakeRule rule) => Change(() => { _state.WakeRules.RemoveAll(r => Same(r.Name, rule.Name)); _state.WakeRules.Add(rule.Clone()); });
    public void RemoveRule(string name) => Change(() => _state.WakeRules.RemoveAll(r => Same(r.Name, name)));

    // ---- starting an app ----

    int RecentWakes() => _state.Wakes.Count(t => t > DateTime.Now.AddDays(-1));

    string? Wake(Message m)
    {
        if (!_state.WakeOn || m.To.Length == 0 || _state.WakeRules.Find(r => Same(r.Name, m.To)) is not { } rule) return null;
        if (Same(m.To, m.Project) || !m.FromPerson && Same(m.To, m.From)) return null; // it is talking to itself
        var app = WakeCommand.NameOf(rule.App);
        var name = $"{app} reads messages for {rule.Name}";
        // One that hasn't started yet will read this message too.
        if (_queue.Jobs().Any(j => j.State == JobState.Queued && j.Group == WakeGroup && j.Name == name)) return $"{app} is already in the queue to read it.";
        if (RecentWakes() >= _state.WakesPerDay) return $"{app} wasn't started, because messages have already started apps {_state.WakesPerDay} times in 24 hours. That is the limit the person set.";
        string command;
        try { command = _command(rule); }
        catch (RigException e) { return $"{app} couldn't be started. {e.Message}"; }
        _queue.Add([new Job
        {
            Name = name, Command = command, Shell = ShellKind.PowerShell, WorkingDir = rule.Folder, Group = WakeGroup, AddedBy = m.FromPerson ? "" : m.From,
            Uses = ["messages"], TimeoutMinutes = 15, NeedsApproval = !m.FromPerson && _queue.ApproveFirst
        }]);
        _state.Wakes.RemoveAll(t => t < DateTime.Now.AddDays(-1));
        _state.Wakes.Add(DateTime.Now);
        return $"{app} is in the queue to read it.";
    }

    void Save()
    {
        try
        {
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_state, Json));
            File.Move(_file + ".tmp", _file, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // still in memory, and the queue page reports a full disk
    }
}
