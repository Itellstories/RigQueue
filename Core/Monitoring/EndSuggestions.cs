using System.Runtime.InteropServices;

namespace RigQueue.Core.Monitoring;

/// <param name="Safe">Nothing is lost by ending it. Otherwise only the person can tell whether they need it.</param>
/// <param name="Processes">The program and everything it started, the program itself first.</param>
public sealed record EndSuggestion(string Name, string Reason, string Detail, bool Safe, IReadOnlyList<ProcessSample> Processes)
{
    /// <summary>When memory is short, Windows moves idle programs out of it first, so what they have in memory would hide the best candidates.</summary>
    public ulong Reserved => Processes.Aggregate(0UL, (sum, p) => sum + p.Reserved);
    /// <summary>What the program was told to do, without where it is: for Python that is the script.</summary>
    public string Arguments => Detail.StartsWith('"') ? Detail[(Detail.IndexOf('"', 1) + 1)..].Trim() : Detail.Contains(' ') ? Detail[Detail.IndexOf(' ')..].Trim() : "";
    public TimeSpan Idle => Processes.Min(p => p.Idle);
}

/// <summary>
/// Finds background programs that could be ended to free memory. Being idle is never enough to call a program unneeded,
/// so only kinds with a known purpose are recommended, and everything that belongs to something in use is left out.
/// </summary>
public static class EndSuggestions
{
    public static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(10);
    const ulong MB = 1 << 20;

    sealed record Rule(bool Safe, string Reason, string[] Names, string[]? CommandLine = null, string? Name = null);

    static readonly Rule[] Rules =
    [
        new(true, "A build left it running so the next one starts faster. The next build starts it again.", ["VBCSCompiler.exe", "MSBuild.exe"], Name: ".NET build helper"),
        new(true, "A build left it running so the next one starts faster. The next build starts it again.", ["dotnet.exe"], ["VBCSCompiler.dll", "nodeReuse:true"], ".NET build helper"),
        new(true, "A build left it running so the next one starts faster. The next build starts it again.", ["java.exe"], ["GradleDaemon", "KotlinCompileDaemon"], "Android or Java build helper"),
        new(true, "It only checks for updates, and starts again by itself.", ["jusched.exe", "AdobeARM.exe", "GoogleUpdate.exe", "MicrosoftEdgeUpdate.exe"]),
        new(true, "Edge stays ready in the background so it opens faster. It has no window open.", ["msedge.exe"], ["--no-startup-window"]),
        new(true, "A helper for Adobe's start screens. Adobe apps start it again when they need it.", ["CCXProcess.exe"]),
        new(false, "A game launcher with no window open. Updates stop until you open it again.", ["steam.exe", "EpicGamesLauncher.exe", "EADesktop.exe", "UbisoftConnect.exe", "upc.exe", "Battle.net.exe", "GalaxyClient.exe"]),
        new(false, "A chat app with no window open. You won't get messages or calls until you open it again.", ["Discord.exe", "Slack.exe", "ms-teams.exe", "Teams.exe", "Telegram.exe", "WhatsApp.exe", "Signal.exe", "Zoom.exe", "Skype.exe"]),
    ];

    // Programs that start others without being the reason those others are running.
    static readonly HashSet<string> Starters = new(StringComparer.OrdinalIgnoreCase)
        { "System", "explorer.exe", "svchost.exe", "services.exe", "wininit.exe", "winlogon.exe", "userinit.exe", "sihost.exe", "taskhostw.exe", "RuntimeBroker.exe" };

    // RigQueue and what works for it. An AI app that has the queue open is in use as well.
    static readonly HashSet<string> Ours = new(StringComparer.OrdinalIgnoreCase) { "RigQueue.exe", "rigq.exe", "TaskDeck.exe", "deck.exe", "adb.exe" };

    // Waiting quietly is what a script does, so a shell is never offered.
    static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase)
        { "bash.exe", "sh.exe", "zsh.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "ssh.exe", "sleep.exe", "tee.exe", "timeout.exe", "git.exe", "wsl.exe" };

    // Quiet by nature and doing a job: security, drivers, sync and backup, passwords, VPN, sound, input. Looked for in the path and the description.
    static readonly string[] NeverUnknown =
    [
        "norton", "avast", "avg", "mcafee", "bitdefender", "kaspersky", "eset", "malwarebytes", "defender", "sophos", "crowdstrike", "sentinel", "trend micro", "f-secure", "webroot", "panda", "firewall", "antivirus", "security",
        "nvidia", "amd", "radeon", "intel", "realtek", "synaptics", "elan", "logi", "razer", "corsair", "steelseries", "wacom", "dolby", "nahimic", "driver", "fan", "touchpad", "keyboard", "hotkey",
        "onedrive", "googledrive", "google drive", "drivefs", "dropbox", "icloud", "syncthing", "nextcloud", "backup", "sync",
        "1password", "bitwarden", "keepass", "lastpass", "vpn", "tailscale", "wireguard", "zerotier", "openvpn", "remote", "teamviewer", "anydesk",
        "spotify", "music", "audio", "sound", "voice", "accessib", "nvda", "autohotkey", @"\windowsapps\microsoft",
    ];

    public static List<EndSuggestion> Find(IReadOnlyList<ProcessSample> all, Dictionary<int, string> jobs) =>
        Find(all, jobs, Environment.UserName, ProcessSampler.CommandLine, Listening());

    /// <param name="jobs">Processes that belong to a running job.</param>
    /// <param name="listening">Processes other programs can connect to over the network.</param>
    public static List<EndSuggestion> Find(IReadOnlyList<ProcessSample> all, Dictionary<int, string> jobs, string user, Func<int, string> commandLine, IReadOnlySet<int> listening)
    {
        var byPid = all.ToDictionary(p => p.Pid);
        ProcessSample Root(ProcessSample p)
        {
            // A parent that is newer than its child only reuses the id of the real one, which has ended.
            while (byPid.TryGetValue(p.ParentPid, out var parent) && parent.Pid != p.Pid && parent.CreateTime <= p.CreateTime && !Starters.Contains(parent.Name)) p = parent;
            return p;
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var found = new List<EndSuggestion>();
        foreach (var family in all.Where(p => p.Pid > 4).GroupBy(Root))
        {
            var root = family.Key;
            if (family.Any(p => p.IsApp || p.Idle < QuietFor || p.Suspended || jobs.ContainsKey(p.Pid) || Ours.Contains(p.Name) || !p.User.Equals(user, StringComparison.OrdinalIgnoreCase))) continue;
            if (root.Path.Length == 0 || root.Path.StartsWith(windows, StringComparison.OrdinalIgnoreCase)) continue;
            var members = family.OrderBy(p => p != root).ThenBy(p => p.CreateTime).ToList();
            var memory = members.Aggregate(0UL, (sum, p) => sum + p.Reserved);

            var command = commandLine(root.Pid);
            var rule = Rules.FirstOrDefault(r => r.Names.Contains(root.Name, StringComparer.OrdinalIgnoreCase) && (r.CommandLine is not { } parts || parts.Any(x => command.Contains(x, StringComparison.OrdinalIgnoreCase))));
            if (rule is not null) { found.Add(new(rule.Name ?? root.Description, rule.Reason, command, rule.Safe, members)); continue; }

            if (memory < 50 * MB || members.Any(p => listening.Contains(p.Pid) || Shells.Contains(p.Name))) continue;
            var path = root.Path.StartsWith(home, StringComparison.OrdinalIgnoreCase) ? root.Path[home.Length..] : root.Path; // the person's name could contain one of the words
            if (NeverUnknown.Any(word => path.Contains(word, StringComparison.OrdinalIgnoreCase) || root.Description.Contains(word, StringComparison.OrdinalIgnoreCase))) continue;
            found.Add(new(root.Description, "RigQueue doesn't know this program. It has no window and is quiet, but it may be waiting for something.", command, false, members));
        }

        // Several copies left by several builds are one thing to decide about.
        return found.GroupBy(s => (s.Processes[0].Path.ToLowerInvariant(), s.Safe, s.Reason, s.Safe ? "" : s.Detail))
            .Select(g => g.First() with { Processes = [.. g.SelectMany(s => s.Processes)] })
            .Where(s => s.Reserved >= 20 * MB) // only now: a build leaves many small helpers
            .OrderByDescending(s => s.Safe).ThenByDescending(s => s.Reserved).ToList();
    }

    /// <summary>Processes with an open TCP port.</summary>
    static unsafe HashSet<int> Listening()
    {
        var found = new HashSet<int>();
        foreach (var (family, row, pid) in new[] { (2, 24, 20), (23, 56, 52) }) // IPv4 and IPv6
        {
            var size = 0;
            GetExtendedTcpTable(null, ref size, false, family, 3, 0); // 3 = listeners with their process
            var buffer = new byte[size += 4096];
            fixed (byte* p = buffer)
            {
                if (GetExtendedTcpTable(p, ref size, false, family, 3, 0) != 0) continue;
                for (var i = 0; i < *(int*)p; i++) found.Add(*(int*)(p + 4 + i * row + pid));
            }
        }
        return found;
    }

    [DllImport("iphlpapi.dll")] static extern unsafe uint GetExtendedTcpTable(byte* table, ref int size, bool sorted, int family, int kind, uint reserved);
}
