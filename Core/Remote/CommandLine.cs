using System.Text;
using System.Text.Json.Nodes;

namespace RigQueue.Core.Remote;

/// <summary>What rigq.exe does.</summary>
public static class CommandLine
{
    const string Help = """
        Adds jobs to the RigQueue queue and checks on them. RigQueue has to be open.

        rigq add "<command>" [options]   Add a job and print its id
            --name <text>                What to call it
            --device <name>              Where to run it (default: This PC)
            --shell cmd|powershell|sh    What the command is written for
            --folder <path>              Where to run it (default on this PC: the current folder)
            --at <time>                  Earliest start: 22:30, +90m, +2h or 2026-01-31T22:30
            --after <id>                 Start only once this job has succeeded
            --cpu-below <percent>        Start only when the CPU is less busy than this
            --gpu-below <percent>        Start only when the GPU is less busy than this
            --free-memory <GB>           Start only with this much memory free
            --time-limit <minutes>       Stop it after this long
            --max-memory <GB>            Stop it if it uses more memory than this
            --retries <number>           Try again this often if it fails
            --group <name>               The project it belongs to
            --uses <a,b>                 What it needs to itself, such as gpu or emulator
            --repeat <when>              every 30m, every 6h, daily 02:30, weekdays 09:00 or mon,thu 18:00
            --wait                       Wait for it to end and show its output

        rigq list [--all] [--group <name>]   Unfinished jobs, or all of them
        rigq show <id>                   One job, with the end of its output
        rigq wait <id>                   Wait for a job to end; exits with its exit code
        rigq cancel|pause|resume <id>    Stop, freeze or continue a job
        rigq hold|release <id>           Keep a waiting job from starting, or let it
        rigq again <id>                  Run a finished job again
        rigq pause-group <name>          Start no new jobs from a group
        rigq resume-group <name>         Let them start again
        rigq devices                     The devices that can run jobs
        rigq post "<text>" [options]     Leave a message for the AI apps on this PC
            --to <name>                  A project, an app or person (default: everyone)
            --project <name>             The project it comes from (default: the current folder's name)
            --reply <id>                 The message it answers
        rigq messages [--project <name>]     The latest messages, or those for one project
            --after <id>                 Only newer ones
            --wait                       Wait for the next one
        rigq mcp                         MCP server for AI apps, over standard input and output

        For every command: --json prints JSON, --from <name> says who is asking, --data <folder> picks another queue.
        """;

    static readonly Dictionary<string, string> AddOptions = new()
    {
        ["--name"] = "name", ["--device"] = "device", ["--shell"] = "shell", ["--folder"] = "folder", ["--at"] = "start_at", ["--after"] = "after_job",
        ["--cpu-below"] = "max_cpu_percent", ["--gpu-below"] = "max_gpu_percent", ["--free-memory"] = "min_free_memory_gb", ["--time-limit"] = "time_limit_minutes", ["--retries"] = "retries",
        ["--max-memory"] = "max_memory_gb", ["--group"] = "group", ["--uses"] = "uses", ["--repeat"] = "repeat"
    };

    public static async Task<int> Run(string[] arguments, TextReader input, TextWriter output, TextWriter errors)
    {
        try
        {
            var args = arguments.ToList();
            var from = TakeOption(args, "--from");
            var data = TakeOption(args, "--data") ?? RigLink.DefaultDataDir;
            if (args.Count == 0 || args[0] is "help" or "--help" or "-h" or "/?") { await output.WriteLineAsync(Help); return 0; }
            var verb = args[0].ToLowerInvariant();
            args.RemoveAt(0);
            if (verb == "mcp") { Finish(args, 0); Preload.Everything(System.Reflection.Assembly.GetEntryAssembly()!); await new McpServer(data, from, input, output).Run(); return 0; }

            var json = args.Remove("--json");
            Task<JsonObject> Ask(string op, JsonObject values, TimeSpan wait = default) => Waiting.Ask(data, from ?? "Command line", op, values, wait, more: new JsonObject { ["client"] = TrialRun.Me() });
            async Task Show(JsonObject result, string text) => await output.WriteLineAsync(json ? RigLink.Text(result, true) : text);

            switch (verb)
            {
                case "add":
                {
                    var wait = args.Remove("--wait");
                    var values = new JsonObject { ["caller_folder"] = Environment.CurrentDirectory };
                    foreach (var (option, setting) in AddOptions) if (TakeOption(args, option) is { } value) values[setting] = value;
                    if (values["folder"] is { } folder && (values["device"]?.ToString() ?? "This PC").Equals("This PC", StringComparison.OrdinalIgnoreCase)) values["folder"] = Path.GetFullPath(folder.ToString());
                    values["command"] = Finish(args, 1, "Put the whole command in quotes, like: rigq add \"npm test\"")[0];
                    var job = await Ask("add_job", values);
                    if (wait) { await errors.WriteLineAsync(Summary(job)); return await WaitFor(job["id"]!.ToString()); }
                    await Show(job, Summary(job));
                    return 0;
                }
                case "list":
                {
                    var all = args.Remove("--all");
                    var group = TakeOption(args, "--group");
                    Finish(args, 0);
                    var result = await Ask("list_jobs", new JsonObject { ["show"] = all ? "all" : "unfinished", ["limit"] = 500, ["group"] = group });
                    var jobs = result["jobs"]!.AsArray();
                    await Show(result, jobs.Count == 0 ? "No jobs." : Table(["ID", "STATUS", "DEVICE", "JOB", "DETAILS"], jobs.Select(j => (string[])[.. Row(j!, "id", "status", "device", "name"), Why(j!)])));
                    return 0;
                }
                case "show":
                {
                    var job = await Ask("get_job", new JsonObject { ["job"] = Finish(args, 1, "Give the job's id.")[0] });
                    await Show(job, Details(job));
                    return 0;
                }
                case "wait": return await WaitFor(Finish(args, 1, "Give the job's id.")[0]);
                case "cancel" or "pause" or "resume" or "hold" or "release" or "again":
                {
                    var job = await Ask("control_job", new JsonObject { ["job"] = Finish(args, 1, "Give the job's id.")[0], ["action"] = verb == "again" ? "run_again" : verb });
                    await Show(job, verb == "cancel" && !Waiting.Ended(job) ? $"{job["id"]}  stopping: {job["name"]}" : Summary(job));
                    return 0;
                }
                case "pause-group" or "resume-group":
                {
                    var result = await Ask("control_group", new JsonObject { ["group"] = Finish(args, 1, "Give the group's name.")[0], ["action"] = verb[..^6] });
                    await Show(result, $"{result["group"]} is {(verb == "pause-group" ? "paused" : "no longer paused")}: {result["running"]} running, {result["waiting"]} waiting");
                    return 0;
                }
                case "devices":
                {
                    Finish(args, 0);
                    var result = await Ask("list_devices", []);
                    await Show(result, Table(["DEVICE", "ONLINE", "RUNNING", "WAITING", "SHELLS"], result["devices"]!.AsArray().Select(d =>
                        (string[])[d!["name"]!.ToString(), d["online"]!.GetValue<bool>() ? "yes" : "no", d["running"]!.ToString(), d["waiting"]!.ToString(), string.Join(", ", d["shells"]!.AsArray())])));
                    return 0;
                }
                case "post":
                {
                    var values = new JsonObject { ["project"] = TakeOption(args, "--project") ?? new DirectoryInfo(Environment.CurrentDirectory).Name.Trim('\\', ':'), ["to"] = TakeOption(args, "--to"), ["reply_to"] = TakeOption(args, "--reply") };
                    values["text"] = Finish(args, 1, "Put the whole message in quotes, like: rigq post \"The tests are done\"")[0];
                    var result = await Ask("post_message", values);
                    await Show(result, $"{result["id"]}  to {result["to"]}. {result["delivery"]}{(result["warning"] is { } warning ? "\n" + warning : "")}");
                    return 0;
                }
                case "messages":
                {
                    var wait = args.Remove("--wait");
                    var project = TakeOption(args, "--project");
                    JsonObject Values(string? after) => new() { ["project"] = project, ["everyone"] = project is null, ["after"] = after };
                    var after = TakeOption(args, "--after");
                    Finish(args, 0);
                    if (wait) after ??= (await Ask("read_messages", Values(null)))["read_to"]!.ToString();
                    var result = await Waiting.Ask(data, from ?? "Command line", "read_messages", Values(after), wait ? TimeSpan.FromDays(365) : default, Waiting.Arrived);
                    await Show(result, result["messages"]!.AsArray() is { Count: > 0 } list ? string.Join("\n\n", list.Select(MessageText)) : "No messages.");
                    return 0;
                }
                default: throw new RigException($"There is no command “{verb}”. Run rigq help to see them.");
            }

            async Task<int> WaitFor(string id)
            {
                var job = await Ask("get_job", new JsonObject { ["job"] = id, ["output_lines"] = 0 });
                if (job["status"]!.ToString() == "needs approval") await errors.WriteLineAsync("Approve it in the RigQueue window to let it run.");
                job = await Ask("get_job", new JsonObject { ["job"] = id, ["output_lines"] = 2000 }, TimeSpan.FromDays(365));
                await Show(job, Details(job));
                return job["status"]!.ToString() == "succeeded" ? 0 : job["exit_code"]?.GetValue<int>() is { } code and not 0 ? code : 1;
            }
        }
        catch (RigException e) { await errors.WriteLineAsync(e.Message); return 1; }
    }

    static string? TakeOption(List<string> args, string name)
    {
        var i = args.IndexOf(name);
        if (i < 0) return null;
        if (i + 1 >= args.Count) throw new RigException($"{name} needs a value.");
        var value = args[i + 1];
        args.RemoveRange(i, 2);
        return value;
    }

    /// <summary>Checks that exactly the expected number of arguments is left.</summary>
    static List<string> Finish(List<string> args, int count, string problem = "")
    {
        if (args.FirstOrDefault(a => a.StartsWith("--")) is { } unknown) throw new RigException($"There is no option {unknown} here. Run rigq help to see them.");
        return args.Count == count ? args : throw new RigException(problem.Length > 0 ? problem : $"“{args[0]}” doesn't belong here. Run rigq help to see what does.");
    }

    static string Summary(JsonNode job) => $"{job["id"]}  {job["status"]}: {job["name"]}" + (job["waiting_for"] is not null && Why(job) is { Length: > 0 } why ? $" ({why})" : "");

    static string Why(JsonNode job)
    {
        if (job["waiting_for"]?.ToString() is not { } why) return job["message"]?.ToString() ?? "";
        // A set start time already says it.
        return job["expected_start"] is { } at && !why.StartsWith("Starts ") && DateTimeOffset.TryParse(at.ToString(), out var t) && t > DateTimeOffset.Now.AddSeconds(30) ? $"{why}, starts around {t.LocalDateTime:t}" : why;
    }

    static string Details(JsonNode job)
    {
        var text = new StringBuilder(Summary(job));
        if (job["message"]?.ToString() is { } message) text.Append('\n').Append(message);
        if (job["output"]?.ToString() is { Length: > 0 } output) text.Append("\n\n").Append(output);
        return text.ToString();
    }

    static string MessageText(JsonNode? m) =>
        $"{m!["id"]}  {(DateTimeOffset.TryParse(m["time"]!.ToString(), out var t) ? t.LocalDateTime.ToString("d MMM HH:mm") : "")}  {m["from"]}{(m["project"] is { } p ? $" ({p})" : "")} to {m["to"]}{(m["reply_to"]?["id"] is { } r ? $", answering {r}" : "")}\n{m["text"]}";

    static string[] Row(JsonNode node, params string[] names) => names.Select(n => node[n]?.ToString() ?? "").ToArray();

    static string Table(string[] head, IEnumerable<string[]> rows)
    {
        var all = rows.Prepend(head).ToList();
        var widths = head.Select((_, i) => Math.Min(40, all.Max(r => r[i].Length))).ToArray();
        return string.Join('\n', all.Select(r => string.Join("  ", r.Select((c, i) => i == r.Length - 1 ? c : (c.Length > 40 ? c[..39] + "…" : c).PadRight(widths[i]))).TrimEnd()));
    }
}
