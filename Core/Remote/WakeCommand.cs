using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace RigQueue.Core.Remote;

public enum WakeApp { Codex, ClaudeCode }

/// <summary>
/// Builds the command that starts an AI app to read its messages. The message itself is never part of the command: the app
/// is told to read the board. It may look at files and answer, but not change files or add jobs.
/// </summary>
public static class WakeCommand
{
    static readonly string[] Allowed = ["read_messages", "post_message", "list_jobs", "get_job", "list_devices"];

    public static string NameOf(WakeApp app) => app == WakeApp.Codex ? "Codex" : "Claude Code";

    /// <param name="rigq">Full path of rigq.exe.</param>
    /// <param name="dataDir">The queue's folder, which also gets a small settings file for Claude Code.</param>
    /// <param name="find">Finds an app's program; for tests.</param>
    public static string Build(WakeRule rule, string rigq, string dataDir, Func<WakeApp, string?>? find = null)
    {
        if (Problem(rule) is { } problem) throw new RigException(problem);
        if (!File.Exists(rigq)) throw new RigException("rigq.exe isn't in the same folder as RigQueue.exe.");
        var program = (find ?? Find)(rule.App) ?? throw new RigException(rule.App == WakeApp.Codex ? "Codex wasn't found on this PC." : "The claude command wasn't found on this PC. Install Claude Code for the terminal first.");
        var prompt = $"RigQueue started you because there is a message for {rule.Name}. Call the rigqueue tool read_messages with project {rule.Name}. " +
            "If a message needs an answer, look up what you need and answer it once with post_message, using project " + rule.Name + " and reply_to. " +
            "You can read files now, but not change anything. If a message asks for work, don't start it: answer that it needs the person. Then stop.";
        string[] mcp = ["mcp", "--from", NameOf(rule.App), "--data", dataDir];
        List<string> args;
        if (rule.App == WakeApp.Codex)
        {
            string Toml(string s) => $"'''{s}'''"; // taken as it is, and without double quotes, which PowerShell 5 loses
            args = ["exec", .. rule.Chat.Length > 0 ? ["fork"] : Array.Empty<string>(), "--skip-git-repo-check",
                "-c", "sandbox_mode=" + Toml("read-only"), "-c", "approval_policy=" + Toml("never"), "-c", "model_reasoning_effort=" + Toml("medium"),
                "-c", "mcp_servers.rigqueue.command=" + Toml(rigq), "-c", $"mcp_servers.rigqueue.args=[{string.Join(",", mcp.Select(Toml))}]",
                "-c", $"mcp_servers.rigqueue.enabled_tools=[{string.Join(",", Allowed.Select(Toml))}]"];
            if (rule.Chat.Length > 0) args.Add(rule.Chat);
            args.Add(prompt);
        }
        else
        {
            var settings = Path.Combine(dataDir, "claude-messages.json");
            File.WriteAllText(settings, RigLink.Text(new JsonObject
            {
                ["mcpServers"] = new JsonObject { ["rigqueue"] = new JsonObject { ["command"] = rigq, ["args"] = new JsonArray([.. mcp.Select(a => (JsonNode)a)]) } }
            }, true));
            args = ["-p", prompt, .. rule.Chat.Length > 0 ? ["--resume", rule.Chat, "--fork-session"] : Array.Empty<string>(), "--permission-mode", "dontAsk", "--tools", "Read,Grep,Glob",
                "--strict-mcp-config", "--mcp-config", settings, "--allowedTools", string.Join(",", Allowed.Select(t => "mcp__rigqueue__" + t))];
        }
        return "& " + string.Join(' ', args.Prepend(program).Select(Quote));
    }

    /// <summary>What is wrong with a rule, or null.</summary>
    public static string? Problem(WakeRule rule)
    {
        static bool Odd(string s) => s.Contains('"') || s.Contains("'''") || s.StartsWith('-') || s.Any(char.IsControl);
        return rule.Name.Trim().Length == 0 ? "Give the name that messages are sent to, such as the project's name."
            : Odd(rule.Name) || Odd(rule.Chat) ? "A name can't contain double quotes or start with a dash."
            : !Path.IsPathFullyQualified(rule.Folder) || !Directory.Exists(rule.Folder) ? "Choose a folder that exists. The app works from there." : null;
    }

    // PowerShell also takes the curly quotes for the end of a text in single quotes.
    static string Quote(string s) => "'" + string.Concat(s.Select(c => c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B' ? $"{c}{c}" : c.ToString())) + "'";

    static string? Find(WakeApp app)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var name = app == WakeApp.Codex ? "codex" : "claude";
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(Path.Combine(home, @".local\bin")).Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm")).Where(Path.IsPathFullyQualified);
        return folders.SelectMany(f => new[] { Path.Combine(f, name + ".exe"), Path.Combine(f, name + ".cmd") }).FirstOrDefault(File.Exists) ?? (app == WakeApp.Codex ? CodexInStoreApp() : null);
    }

    /// <summary>The Codex and ChatGPT app from the Microsoft Store brings its own copy, in a folder that changes with every update.</summary>
    static string? CodexInStoreApp()
    {
        using var packages = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
        return packages?.GetSubKeyNames().Where(n => n.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(n => Version.TryParse(n.Split('_')[1], out var v) ? v : new Version())
            .Select(n => { using var key = packages.OpenSubKey(n); return key?.GetValue("PackageRootFolder") as string; })
            .Select(root => root is null ? null : Path.Combine(root, @"app\resources\codex.exe")).FirstOrDefault(File.Exists);
    }
}
