using System.Globalization;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RigQueue.Core.Queue;

namespace RigQueue.Core.Remote;

/// <summary>
/// Lets AI apps and the command line use the queue of the running app. Only this Windows account on this PC can connect.
/// What a program adds joins the queue like any other job. The person can choose to approve such jobs in the window first;
/// programs can then only change their own.
/// </summary>
public sealed partial class RigServer : IDisposable
{
    const int MaxWaiting = 500;

    readonly string _name;
    readonly QueueEngine _queue;
    readonly MessageBoard _board;
    readonly TrialRun _trial = new();
    readonly Func<Device, DeviceStatus> _status;
    readonly Func<Device, Load?> _load;
    readonly CancellationTokenSource _stop = new();

    public RigServer(string dataDir, QueueEngine queue, MessageBoard board, Func<Device, DeviceStatus> status, Func<Device, Load?> load)
    {
        (_name, _queue, _board, _status, _load) = (RigLink.Key(dataDir), queue, board, status, load);
        _ = Task.Run(Listen);
    }

    public void Dispose() => _stop.Cancel();

    NamedPipeServerStream Open()
    {
        // The owner is the account, or Administrators when running elevated. That keeps ordinary programs from handing
        // commands to an elevated RigQueue. Refusing network sign-ins keeps other computers out, since Windows shares pipes.
        using var me = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetOwner(me.Owner!);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(me.Owner!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    async Task Listen()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = Open();
                await pipe.WaitForConnectionAsync(_stop.Token);
                var connected = pipe;
                pipe = null;
                _ = Task.Run(() => Serve(connected));
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(500); }
            finally { pipe?.Dispose(); }
        }
    }

    async Task Serve(NamedPipeServerStream pipe)
    {
        await using var _ = pipe;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            if (await RigLink.ReadLine(pipe, timeout.Token) is not { } line) return;
            var answer = Answer(line);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await RigLink.WriteLine(pipe, answer, timeout.Token);
            pipe.WaitForPipeDrain();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { } // the program went away
    }

    JsonObject Answer(string line)
    {
        try
        {
            if (JsonNode.Parse(line) is not JsonObject request) throw new RigException("That isn't a request RigQueue understands.");
            if (!_queue.OutsideAccess) throw new RigException("The person using this PC has turned off access for AI apps and the command line. They can turn it on again on the AI apps page in RigQueue.");
            var from = OneLine((request["from"] as JsonValue)?.ToString() ?? "", 40);
            if (from.Length == 0 || from.Equals(MessageBoard.Person, StringComparison.OrdinalIgnoreCase)) from = "Unnamed program";
            var session = OneLine((request["session"] as JsonValue)?.ToString() ?? "", 40);
            var values = request["args"] as JsonObject ?? [];
            var args = new Args(values);
            var op = (request["op"] as JsonValue)?.ToString();
            JsonObject Once(Func<JsonObject> work) => _trial.Once($"{from} {op} {RigLink.Text(values)}", request["client"] as JsonObject, work);
            _queue.SawApp(from);
            var result = op switch
            {
                "add_job" => Once(() => AddJob(from, args)),
                "add_jobs" => AddJobs(from, args),
                "list_jobs" => ListJobs(args),
                "get_job" => GetJob(args),
                "control_job" => Once(() => ControlJob(from, args)),
                "control_group" => ControlGroup(from, args),
                "list_devices" => ListDevices(args),
                "post_message" => Once(() => PostMessage(from, session, args)),
                "read_messages" => ReadMessages(from, session, args),
                _ => throw new RigException("This version of RigQueue doesn't know that request. Use the rigq.exe that came with it.")
            };
            if (request["inbox"] is JsonArray inbox && Inbox(from, session, inbox) is { } note) result["new_messages"] = note;
            return new JsonObject { ["result"] = result };
        }
        catch (RigException e) { return new JsonObject { ["error"] = e.Message }; }
        catch (JsonException) { return new JsonObject { ["error"] = "That isn't a request RigQueue understands." }; }
        catch (Exception e) { return new JsonObject { ["error"] = "RigQueue hit a problem: " + e.Message }; }
    }

    // ---- requests ----

    JsonObject AddJob(string from, Args args)
    {
        var job = Build(from, args);
        MakeRoom(1);
        _queue.Add([job]);
        return Describe(Find(job.Id.ToString()), true);
    }

    /// <summary>Adds a whole list or, when something in it is wrong, none of it.</summary>
    JsonObject AddJobs(string from, Args args)
    {
        var items = args.List("jobs");
        var stop = args.Flag("stop_on_failure");
        var group = args.Text("group");
        args.Done();
        if (items.Count == 0) throw new RigException("jobs is empty. Give at least one job.");
        var jobs = new List<Job>();
        foreach (var item in items)
        {
            if (group is not null && item["group"] is null) item["group"] = group;
            try
            {
                jobs.Add(Build(from, new Args(item)));
                if (stop && jobs.Count > 1 && jobs[^1].AfterJobId is null)
                {
                    jobs[^1].AfterJobId = jobs[^2].Id;
                    Refuse(jobs[^1]);
                }
            }
            catch (RigException e) when (items.Count > 1) { throw new RigException($"Nothing was added. Job {items.IndexOf(item) + 1} of {items.Count}: {e.Message}"); }
        }
        MakeRoom(jobs.Count);
        _queue.Add(jobs);
        return new JsonObject { ["now"] = Time(DateTime.Now), ["queue_paused"] = _queue.QueuePaused, ["jobs"] = new JsonArray([.. jobs.Select(j => (JsonNode)Describe(Find(j.Id.ToString()), false))]) };
    }

    void MakeRoom(int count)
    {
        if (_queue.Jobs().Count(j => j.AddedBy.Length > 0 && j.State == JobState.Queued) + count > MaxWaiting)
            throw new RigException($"Programs can have at most {MaxWaiting} jobs waiting. Let some finish or cancel them first.");
    }

    void Refuse(Job job)
    {
        if (job.Conflict(_queue.Devices().First(d => d.Id == job.DeviceId)) is { } problem) throw new RigException(problem);
    }

    Job Build(string from, Args args)
    {
        var command = args.Text("command")?.ReplaceLineEndings("\n").Trim() ?? "";
        if (command.Length == 0) throw new RigException("command is missing. Give the command to run.");
        if (command.Length > 30_000) throw new RigException("The command is too long. Save it as a script file and run that instead.");
        // People judge a job by what they can see, so refuse text that is displayed differently from what would run.
        if (command.Any(c => char.IsControl(c) && c is not ('\n' or '\t') || IsHidden(c))) throw new RigException("The command contains invisible control characters. Remove them and try again.");

        var device = FindDevice(args.Text("device"));
        var shells = Shells(device);
        var shell = shells[0];
        if (args.Text("shell") is { Length: > 0 } wanted)
        {
            shell = wanted.ToLowerInvariant() switch { "cmd" => ShellKind.Cmd, "powershell" => ShellKind.PowerShell, "sh" => ShellKind.Device, _ => (ShellKind)(-1) };
            if (!shells.Contains(shell)) throw new RigException($"{device.Name} can't use the shell “{wanted}”. Use {string.Join(" or ", shells.Select(ShellName))}.");
        }
        var local = device.Kind is DeviceKind.ThisPc or DeviceKind.Attached || device.Kind == DeviceKind.Android && shell != ShellKind.Device;
        var folder = args.Text("folder")?.Trim() ?? "";
        var callerFolder = args.Text("caller_folder")?.Trim() ?? "";
        if (folder.Length == 0 && local) folder = callerFolder;
        if (folder.Any(c => char.IsControl(c) || IsHidden(c))) throw new RigException("The folder contains characters that can't be used.");
        if (local && folder.Length > 0 && !Path.IsPathFullyQualified(folder)) throw new RigException($"Give the whole path of the folder, not “{folder}”.");
        if (local && folder.Length > 0 && !Directory.Exists(folder)) throw new RigException($"The folder {folder} doesn't exist.");

        var repeat = args.Text("repeat")?.Trim() ?? "";
        if (repeat.Length > 0) repeat = RepeatRule.Parse(repeat)?.ToString() ?? throw new RigException($"“{OneLine(repeat, 40)}” isn't a way to repeat. Use {RepeatRule.Examples}.");
        var uses = args.Words("uses").Select(u => OneLine(u, 40)).Where(u => u.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (uses.Length > 10) throw new RigException("uses can name at most 10 things.");
        var name = OneLine(args.Text("name") ?? "", 100);
        var job = new Job
        {
            Command = command, Name = name.Length > 0 ? name : OneLine(command.Split('\n')[0], 60), DeviceId = device.Id, Shell = shell, WorkingDir = folder,
            AfterJobId = args.Text("after_job") is { Length: > 0 } after ? Find(after).Id : null,
            NotBefore = args.Text("start_at") is { Length: > 0 } at ? ReadTime(at, DateTime.Now) : null,
            MaxCpu = args.Number("max_cpu_percent", 1, 100), MaxGpu = args.Number("max_gpu_percent", 1, 100), MinFreeMemoryGb = args.Number("min_free_memory_gb", 0.1, 4096),
            TimeoutMinutes = args.Number("time_limit_minutes", 0.1, 100_000), Retries = (int)(args.Number("retries", 0, 100) ?? 0),
            MaxMemoryGb = args.Number("max_memory_gb", 0.1, 4096), Group = OneLine(args.Text("group") ?? "", 40), Uses = uses, Repeat = repeat,
            AddedBy = from, NeedsApproval = _queue.ApproveFirst
        };
        args.Done();
        Refuse(job);
        return job;
    }

    JsonObject ListJobs(Args args)
    {
        var show = args.Text("show")?.ToLowerInvariant() ?? "all";
        var limit = (int)(args.Number("limit", 1, 500) ?? 50);
        var group = args.Text("group")?.Trim() ?? "";
        args.Done();
        var jobs = _queue.Jobs();
        if (group.Length > 0) jobs.RemoveAll(j => !j.Group.Equals(group, StringComparison.OrdinalIgnoreCase));
        var picked = jobs.Where(j => j.IsActive).Concat(jobs.Where(j => j.State == JobState.Queued)).Concat(jobs.Where(j => j.IsFinished).OrderByDescending(j => j.Finished));
        picked = show switch
        {
            "all" => picked, "unfinished" => picked.Where(j => !j.IsFinished), "finished" => picked.Where(j => j.IsFinished),
            _ => throw new RigException("show must be all, unfinished or finished.")
        };
        var list = picked.ToList();
        return new JsonObject
        {
            ["now"] = Time(DateTime.Now), ["queue_paused"] = _queue.QueuePaused, ["paused_groups"] = new JsonArray([.. _queue.PausedGroups().Select(g => (JsonNode)g)]), ["total"] = list.Count,
            ["jobs"] = new JsonArray([.. list.Take(limit).Select(j => (JsonNode)Describe(j, false))])
        };
    }

    JsonObject GetJob(Args args)
    {
        var job = Find(args.Text("job") ?? "");
        var lines = (int)(args.Number("output_lines", 0, 2000) ?? 100);
        args.Done();
        var result = Describe(job, true);
        var (output, cut) = LogText.Tail(_queue.LogPath(job.Id), lines);
        result["output"] = output;
        if (cut) result["output_cut"] = "Only the end of the output is shown.";
        return result;
    }

    JsonObject ControlJob(string from, Args args)
    {
        var job = Find(args.Text("job") ?? "");
        var action = args.Text("action")?.ToLowerInvariant() ?? "";
        args.Done();
        var approve = _queue.ApproveFirst;
        if (approve && !job.AddedBy.Equals(from, StringComparison.OrdinalIgnoreCase))
            throw new RigException($"“{job.Name}” wasn't added by {from}, so it can't change it. That needs the approval setting on the AI apps page in RigQueue to be off.");

        void Need(bool ok, string problem) { if (!ok) throw new RigException($"“{job.Name}” {problem}"); }
        switch (action)
        {
            case "cancel":
                Need(!job.IsFinished, "has already ended.");
                _queue.Cancel(job.Id, from);
                break;
            case "pause" or "resume":
                Need(job.IsActive, "isn't running. Use hold or release for a job that is waiting.");
                Need(_queue.SetJobPaused(job.Id, action == "pause"), $"couldn't be {(action == "pause" ? "paused" : "resumed")}. It may already be, or its device can't do that.");
                break;
            case "hold" or "release":
                Need(job.State == JobState.Queued, "isn't waiting any more.");
                _queue.SetHold(job.Id, action == "hold");
                break;
            case "run_again":
                Need(job.IsFinished, "hasn't ended yet.");
                _queue.RunAgain(job.Id, approve);
                break;
            default: throw new RigException("action must be cancel, pause, resume, hold, release or run_again.");
        }
        return Describe(Find(job.Id.ToString()), true);
    }

    JsonObject ControlGroup(string from, Args args)
    {
        var group = OneLine(args.Text("group") ?? "", 40);
        var action = args.Text("action")?.ToLowerInvariant() ?? "";
        args.Done();
        if (group.Length == 0) throw new RigException("group is missing. Give the group's name.");
        if (action is not ("pause" or "resume")) throw new RigException("action must be pause or resume.");
        if (_queue.ApproveFirst) throw new RigException($"{from} can't pause or resume a group while the approval setting on the AI apps page in RigQueue is on.");
        var jobs = _queue.Jobs().Where(j => j.Group.Equals(group, StringComparison.OrdinalIgnoreCase)).ToList();
        if (jobs.Count == 0 && !_queue.PausedGroups().Contains(group, StringComparer.OrdinalIgnoreCase)) throw new RigException($"No job is in a group called “{group}”.");
        if (jobs.Count > 0) group = jobs[0].Group; // as it is spelled in the queue
        _queue.SetGroupPaused(group, action == "pause");
        return new JsonObject { ["group"] = group, ["paused"] = action == "pause", ["running"] = jobs.Count(j => j.IsActive), ["waiting"] = jobs.Count(j => j.State == JobState.Queued) };
    }

    JsonObject ListDevices(Args args)
    {
        args.Done();
        var jobs = _queue.Jobs();
        var devices = new JsonArray();
        foreach (var d in _queue.Devices())
        {
            var status = _status(d);
            var load = status.Online ? _load(d) : null;
            var item = new JsonObject
            {
                ["name"] = d.Name,
                ["kind"] = d.Kind switch { DeviceKind.ThisPc => "this PC", DeviceKind.Android => "Android phone", DeviceKind.Ssh => "computer over SSH", _ => "device plugged into this PC; jobs run on the PC" },
                ["online"] = status.Online, ["shells"] = new JsonArray([.. Shells(d).Select(s => (JsonNode)ShellName(s))]),
                ["jobs_at_once"] = d.Slots, ["running"] = jobs.Count(j => j.DeviceId == d.Id && j.IsActive), ["waiting"] = jobs.Count(j => j.DeviceId == d.Id && j.State == JobState.Queued)
            };
            if (status.Message.Length > 0) item["status"] = status.Message;
            if (status.System.Length > 0) item["system"] = status.System;
            if (d.Paused) item["paused"] = true;
            if (load?.Cpu is { } cpu) item["cpu_percent"] = Math.Round(cpu);
            if (load?.Gpu is { } gpu) item["gpu_percent"] = Math.Round(gpu);
            if (load?.FreeMemoryGb is { } memory) item["free_memory_gb"] = Math.Round(memory, 1);
            devices.Add((JsonNode)item);
        }
        return new JsonObject { ["now"] = Time(DateTime.Now), ["devices"] = devices };
    }

    // ---- messages ----

    JsonObject PostMessage(string from, string session, Args args)
    {
        var project = Project(args);
        var to = OneLine(args.Text("to") ?? "", 40);
        if (to.Equals("person", StringComparison.OrdinalIgnoreCase)) to = MessageBoard.Person;
        if (to.Equals("everyone", StringComparison.OrdinalIgnoreCase)) to = "";
        var text = string.Concat((args.Text("text") ?? "").ReplaceLineEndings("\n").Where(c => c is '\n' or '\t' || !char.IsControl(c) && !IsHidden(c))).Trim();
        var reply = (int?)args.Number("reply_to", 1, int.MaxValue);
        args.Done();
        var known = to.Length == 0 || to == MessageBoard.Person || Names().Contains(to, StringComparer.OrdinalIgnoreCase);
        var (m, wake) = _board.Post(new Message { From = from, Session = session, Project = project, To = to, ReplyTo = reply, Text = text });
        var result = new JsonObject { ["id"] = m.Id, ["time"] = Time(m.Time), ["to"] = m.To.Length > 0 ? m.To : "everyone" };
        result["delivery"] = wake ?? (m.To == MessageBoard.Person ? "The person sees it on the Messages page in RigQueue." : "They see it the next time they use RigQueue. That may take a while, and nobody is started for it.");
        if (!known) result["warning"] = $"RigQueue doesn't know anyone called {to} yet. It knows: {string.Join(", ", Names().Take(30))}.";
        return result;
    }

    /// <summary>Everyone a message can sensibly be for: apps, and projects that wrote before, have jobs or can be started.</summary>
    List<string> Names() => [.. _queue.OutsideApps().Select(a => a.Name).Concat(_board.WakeRules().Select(r => r.Name)).Concat(_board.Messages().Select(m => m.Project)).Concat(_queue.Jobs().Select(j => j.Group))
        .Where(n => n.Length > 0 && n != MessageBoard.WakeGroup).Distinct(StringComparer.OrdinalIgnoreCase)];

    static string Project(Args args) =>
        OneLine(args.Text("project") ?? "", 40) is { Length: > 0 } project ? project : throw new RigException("project is missing. Give the name of the project you are working on, so others know who is writing.");

    /// <summary>With "after": what others wrote since then, oldest first. Without: the latest messages, read or not.</summary>
    JsonObject ReadMessages(string from, string session, Args args)
    {
        const int most = 20, mostText = 30_000;
        var everyone = args.Flag("everyone");
        var project = everyone ? OneLine(args.Text("project") ?? "", 40) : Project(args);
        var after = (int?)args.Number("after", 0, int.MaxValue);
        args.Done();
        var all = _board.Messages();
        var newest = all.Count > 0 ? all[^1].Id : 0;
        var found = after is { } last ? everyone ? all.Where(m => m.Id > last).ToList() : _board.New(project, from, session, last)
            : all.Where(m => everyone || MessageBoard.IsFor(m, project, from) || m.Project.Equals(project, StringComparison.OrdinalIgnoreCase)).TakeLast(most).ToList();
        var list = new JsonArray();
        var length = 0;
        foreach (var m in found)
        {
            if (list.Count == most || list.Count > 0 && length + m.Text.Length > mostText) break;
            length += m.Text.Length;
            var o = new JsonObject { ["id"] = m.Id, ["time"] = Time(m.Time), ["from"] = m.FromPerson ? MessageBoard.Person : m.From };
            if (m.Project.Length > 0) o["project"] = m.Project;
            o["to"] = m.To.Length > 0 ? m.To : "everyone";
            if (MessageBoard.IsBy(m, session, project)) o["yours"] = true;
            if (m.ReplyTo is { } id) o["reply_to"] = new JsonObject { ["id"] = id, ["text"] = all.Find(x => x.Id == id) is { } first ? OneLine(first.Text, 200) : "(deleted)" };
            o["text"] = m.Text;
            list.Add((JsonNode)o);
        }
        // When not all of them fit, the next read goes on after the last one that did.
        var more = after is not null && list.Count < found.Count;
        var result = new JsonObject { ["now"] = Time(DateTime.Now), ["messages"] = list, ["read_to"] = more ? found[list.Count - 1].Id : Math.Max(newest, after ?? 0) };
        if (more) result["more"] = $"{found.Count - list.Count} more. Read again to see them.";
        return result;
    }

    /// <summary>A line about messages an app hasn't read, which goes with the answer to whatever it asked. Null when there are none.</summary>
    string? Inbox(string from, string session, JsonArray inbox)
    {
        var parts = new List<string>();
        foreach (var item in inbox.OfType<JsonObject>().Take(20))
        {
            var project = OneLine(item["project"]?.ToString() ?? "", 40);
            if (!int.TryParse(item["after"]?.ToString(), out var after)) continue;
            var count = _board.New(project, from, session, after).Count;
            if (count > 0) parts.Add($"{count} for {(project.Length > 0 ? project : from)}");
        }
        return parts.Count == 0 ? null : $"Unread messages: {string.Join(", ", parts)}. Read them with read_messages if that is your project.";
    }

    // ---- helpers ----

    JsonObject Describe(Job j, bool full)
    {
        var o = new JsonObject
        {
            ["id"] = ShortId(j.Id), ["name"] = j.Name, ["status"] = StatusOf(j), ["device"] = _queue.Devices().Find(d => d.Id == j.DeviceId)?.Name ?? "Removed device",
            ["added_by"] = j.AddedBy.Length > 0 ? j.AddedBy : "the person using this PC"
        };
        if (j.State == JobState.Queued) o["waiting_for"] = j.NeedsApproval ? "Someone has to approve it in the RigQueue window" : j.WaitingFor;
        if (_queue.StartTimes().TryGetValue(j.Id, out var expected) && j.State == JobState.Queued) o["expected_start"] = Time(expected);
        if (j.Group.Length > 0) o["group"] = j.Group;
        if (j.Uses.Length > 0) o["uses"] = new JsonArray([.. j.Uses.Select(u => (JsonNode)u)]);
        if (j.Repeat.Length > 0 && !j.IsFinished) o["repeat"] = j.Repeat;
        o["command"] = full || j.Command.Length <= 200 ? j.Command : j.Command[..200] + "…";
        if (full)
        {
            o["shell"] = ShellName(j.Shell);
            if (j.WorkingDir.Length > 0) o["folder"] = j.WorkingDir;
            if (j.OnHold) o["on_hold"] = true;
            if (j.AfterJobId is { } after) o["after_job"] = ShortId(after);
            if (j.NotBefore is { } at) o["start_at"] = Time(at);
            if (j.Attempt > 1) o["attempt"] = j.Attempt;
            if (j.MaxMemoryGb is { } most) o["max_memory_gb"] = most;
            var (cpu, used, reserved) = j.IsActive ? _queue.LiveUsage(j.Id) : new JobUsage(j.CpuSeconds, j.PeakUsed, j.PeakReserved);
            if (reserved > 0) o["cpu_seconds"] = Math.Round(cpu, 1);
            if (used > 0) o["peak_memory_gb"] = Math.Round(used / (double)(1 << 30), 2);
            if (reserved > 0) o["peak_reserved_gb"] = Math.Round(reserved / (double)(1 << 30), 2);
        }
        if (j.Started is { } started && j.State != JobState.Queued)
        {
            o["started"] = Time(started);
            if (j.Finished is { } finished && j.IsFinished) o["finished"] = Time(finished);
            o["seconds"] = Math.Round(((j.IsFinished ? j.Finished : null) ?? DateTime.Now).Subtract(started).TotalSeconds, 1);
        }
        if (j.ExitCode is { } code) o["exit_code"] = code;
        if (j.Message.Length > 0) o["message"] = j.Message.StartsWith("You ") ? "The person using this PC " + j.Message[4..] : j.Message;
        return o;
    }

    static string StatusOf(Job j) => j.State switch
    {
        JobState.Queued => j.NeedsApproval ? "needs approval" : "waiting", JobState.TimedOut => "timed out", _ => j.State.ToString().ToLowerInvariant()
    };

    static string ShortId(Guid id) => id.ToString("N")[..8];
    static string Time(DateTime t) => t.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
    static string ShellName(ShellKind s) => s switch { ShellKind.Cmd => "cmd", ShellKind.PowerShell => "powershell", _ => "sh" };

    /// <summary>The shells a device's commands can be written for, the usual one first.</summary>
    static ShellKind[] Shells(Device d) => d.Kind switch
    {
        DeviceKind.Android => [ShellKind.Device, ShellKind.Cmd, ShellKind.PowerShell],
        DeviceKind.Ssh when d.Os != RemoteOs.Windows => [ShellKind.Device],
        _ => [ShellKind.Cmd, ShellKind.PowerShell]
    };

    Job Find(string id)
    {
        id = id.Trim().Replace("-", "");
        if (id.Length == 0) throw new RigException("job is missing. Give the job's id.");
        var matches = _queue.Jobs().Where(j => id.Length >= 4 && j.Id.ToString("N").StartsWith(id, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => matches[0], 0 => throw new RigException($"There is no job with the id “{OneLine(id, 40)}”. List the jobs to see their ids."),
            _ => throw new RigException($"More than one job id starts with “{id}”. Give more of it.")
        };
    }

    Device FindDevice(string? name)
    {
        var devices = _queue.Devices();
        if (string.IsNullOrWhiteSpace(name)) return devices.First(d => d.Id == Device.ThisPcId);
        name = name.Trim();
        var matches = devices.Where(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || d.Id == name).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new RigException($"There is no device called “{OneLine(name, 60)}”. There is: {string.Join(", ", devices.Select(d => d.Name))}."),
            _ => throw new RigException($"More than one device is called “{name}”. Rename one in RigQueue first.")
        };
    }

    /// <summary>Reads 22:30 (the next time it is that late), +90m, +2h, or a full date and time.</summary>
    public static DateTime ReadTime(string text, DateTime now)
    {
        text = text.Trim();
        if (FromNow().Match(text) is { Success: true } m && double.TryParse(m.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) && amount <= 100_000)
            return now + m.Groups[2].Value.ToLowerInvariant() switch { "s" => TimeSpan.FromSeconds(amount), "m" => TimeSpan.FromMinutes(amount), "h" => TimeSpan.FromHours(amount), _ => TimeSpan.FromDays(amount) };
        if (TimeOnly.TryParseExact(text, ["H:mm", "H:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return now.Date + time.ToTimeSpan() is var today && today > now ? today : today.AddDays(1);
        if (FullDate().IsMatch(text) && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at))
            return at > now.AddMinutes(-1) ? at : throw new RigException($"The start time {text} has already passed. It is {Time(now)} now.");
        throw new RigException($"“{OneLine(text, 40)}” isn't a start time. Use 22:30, +90m, +2h or 2026-01-31T22:30.");
    }

    [GeneratedRegex(@"^\+(\d+(?:\.\d+)?)([smhd])$", RegexOptions.IgnoreCase)] private static partial Regex FromNow();
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}")] private static partial Regex FullDate();

    /// <summary>Characters that reorder or hide the text around them.</summary>
    static bool IsHidden(char c) => c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or >= '\u200B' and <= '\u200F' or '\u2028' or '\u2029' or '\u2060' or '\uFEFF' or '\u00AD';

    static string OneLine(string s, int max)
    {
        s = string.Concat(s.Select(c => char.IsWhiteSpace(c) ? ' ' : c).Where(c => !char.IsControl(c) && !IsHidden(c))).Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }

    /// <summary>Reads arguments, and refuses ones nobody asked for so that a misspelled condition isn't silently dropped.</summary>
    sealed class Args(JsonObject values)
    {
        readonly HashSet<string> _known = [];

        public string? Text(string name)
        {
            _known.Add(name);
            return values[name] switch { null => null, JsonValue v => v.ToString(), _ => throw new RigException($"{name} must be text.") };
        }

        public bool Flag(string name) => Text(name)?.ToLowerInvariant() switch { null or "" or "false" => false, "true" => true, _ => throw new RigException($"{name} must be true or false.") };

        /// <summary>A list of words, or one text with commas between them.</summary>
        public string[] Words(string name)
        {
            _known.Add(name);
            return values[name] switch
            {
                null => [], JsonValue v => v.ToString().Split(','), JsonArray a when a.All(i => i is JsonValue) => [.. a.Select(i => i!.ToString())],
                _ => throw new RigException($"{name} must be a list of words.")
            };
        }

        public List<JsonObject> List(string name)
        {
            _known.Add(name);
            return values[name] is JsonArray list && list.All(i => i is JsonObject) ? [.. list.Select(i => (JsonObject)i!)] : throw new RigException($"{name} must be a list of jobs.");
        }

        public double? Number(string name, double min, double max)
        {
            if (Text(name) is not { Length: > 0 } text) return null;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n
                : throw new RigException(string.Create(CultureInfo.InvariantCulture, $"{name} must be a number from {min} to {max}."));
        }

        public void Done()
        {
            if (values.Select(v => v.Key).FirstOrDefault(k => !_known.Contains(k)) is { } extra)
                throw new RigException($"There is no setting called “{OneLine(extra, 40)}”. The settings are: {string.Join(", ", _known.Where(k => k != "caller_folder"))}.");
        }
    }
}
