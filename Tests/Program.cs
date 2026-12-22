using System.Diagnostics;
using System.Text;
using TaskDeck.Core.Monitoring;
using TaskDeck.Core.Queue;

// Doubles as a stand-in for ssh.exe: runs the "remote" command through a real shell on this PC, the way sshd would.
if (args.Length > 0 && args[0] == "-T") return FakeSsh(args);

var root = Path.Combine(Path.GetTempPath(), "taskdeck-tests-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);
int passed = 0, failed = 0;
var only = args.FirstOrDefault();

void Test(string name, Action body)
{
    if (only is not null && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) return;
    var clock = Stopwatch.StartNew();
    try { body(); passed++; Console.WriteLine($"pass  {name} ({clock.Elapsed.TotalSeconds:0.0}s)"); }
    catch (Exception e) { failed++; Console.WriteLine($"FAIL  {name}\n      {e.Message}"); }
}
static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }
static void Same<T>(T want, T got, string what) { if (!Equals(want, got)) throw new Exception($"{what}: expected {want}, got {got}"); }

var tools = new Tools { Ssh = Environment.ProcessPath! };
var load = new Load(5, 5, 8);
var online = new Dictionary<string, bool>();
var dirs = 0;

QueueEngine Engine(string? dir = null) =>
    new(dir ?? Path.Combine(root, "deck" + ++dirs), tools, d => new DeviceStatus(online.GetValueOrDefault(d.Id, true), $"{d.Name} is offline"), _ => load);
Job J(string command, Action<Job>? edit = null) { var j = new Job { Name = command.Split('\n')[0], Command = command }; edit?.Invoke(j); return j; }
Job Get(QueueEngine e, Job j) => e.Jobs().Single(x => x.Id == j.Id);
string Log(QueueEngine e, Job j) => File.Exists(e.LogPath(j.Id)) ? ReadShared(e.LogPath(j.Id)) : "";
string ReadShared(string path) { using var s = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)); return s.ReadToEnd(); }
void Until(Func<bool> done, string what, double seconds = 20) { if (!SpinWait.SpinUntil(() => { Thread.Sleep(20); return done(); }, TimeSpan.FromSeconds(seconds))) throw new Exception("Timed out waiting for: " + what); }
Job Finish(QueueEngine e, Job j, double seconds = 20) { Until(() => Get(e, j).IsFinished, $"{j.Name} to finish (state {Get(e, j).State}, {Get(e, j).WaitingFor})", seconds); return Get(e, j); }
Device Ssh(string host, RemoteOs os) => new() { Id = host, Name = host, Kind = DeviceKind.Ssh, Host = host, User = "me", Os = os };
bool Alive(int pid) { try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch (ArgumentException) { return false; } }

// ------------------------------------------------------------ running things on this PC

Test("cmd: output, exit code 0, quotes and symbols", () =>
{
    using var e = Engine();
    var j = J("echo \"a b\" & echo caf\u00e9 100% wow! ^& & if 1==1 (echo yes)");
    e.Add([j]);
    var r = Finish(e, j);
    Same(JobState.Succeeded, r.State, "state");
    var log = Log(e, j);
    Check(log.Contains("\"a b\"") && log.Contains("caf\u00e9 100% wow! &") && log.Contains("yes"), "log was: " + log);
});
Test("cmd: failing exit code is kept", () =>
{
    using var e = Engine();
    var j = J("exit 7"); e.Add([j]);
    var r = Finish(e, j);
    Same(JobState.Failed, r.State, "state"); Same(7, r.ExitCode, "exit code");
});
Test("cmd: several lines run as a script", () =>
{
    using var e = Engine();
    var j = J("set X=5\nfor %%i in (1 2) do echo n%%i-%X%\nexit /b 3"); e.Add([j]);
    var r = Finish(e, j);
    Same(3, r.ExitCode, "exit code"); Check(Log(e, j).Contains("n2-5"), Log(e, j));
});
Test("PowerShell: result follows the last statement", () =>
{
    using var e = Engine();
    Job ok = J("cmd /c exit 4; Write-Output 'h\u00e9llo \"q\"'", j => j.Shell = ShellKind.PowerShell), native = J("cmd /c exit 9", j => j.Shell = ShellKind.PowerShell),
        thrown = J("throw 'broken'", j => j.Shell = ShellKind.PowerShell);
    e.EditDevice(Device.ThisPcId, d => d.Slots = 3);
    e.Add([ok, native, thrown]);
    Same(JobState.Succeeded, Finish(e, ok).State, "ok"); Check(Log(e, ok).Contains("h\u00e9llo \"q\""), Log(e, ok));
    Same(9, Finish(e, native).ExitCode, "native exit code");
    Same(JobState.Failed, Finish(e, thrown).State, "throw"); Check(Log(e, thrown).Contains("broken"), Log(e, thrown));
});
Test("missing working folder is explained", () =>
{
    using var e = Engine();
    var j = J("echo hi", x => x.WorkingDir = @"C:\no\such\folder"); e.Add([j]);
    var r = Finish(e, j);
    Same(JobState.Failed, r.State, "state"); Check(r.Message.Contains("doesn't exist"), r.Message);
});
Test("cancelling ends every child process", () =>
{
    using var e = Engine();
    var j = J("cmd /c \"start /b ping -n 60 127.0.0.1 >nul & ping -n 60 127.0.0.1 >nul\""); e.Add([j]);
    Until(() => e.JobByProcess().Count >= 4, "children to start");
    var pids = e.JobByProcess().Keys.ToList();
    e.Cancel(j.Id);
    Same(JobState.Cancelled, Finish(e, j).State, "state");
    Until(() => !pids.Any(Alive), "all children to end", 5);
});
Test("a job waiting for typing gets none instead of hanging", () =>
{
    using var e = Engine();
    var j = J("set /p X=Name? & echo done"); e.Add([j]);
    Finish(e, j, 8);
});
Test("time limit", () =>
{
    using var e = Engine();
    var j = J("ping -n 30 127.0.0.1", x => x.TimeoutMinutes = 0.02); e.Add([j]);
    Same(JobState.TimedOut, Finish(e, j, 8).State, "state");
});
Test("pausing a job freezes it", () =>
{
    using var e = Engine();
    var j = J("1..100 | % { $_; Start-Sleep -Milliseconds 100 }", x => x.Shell = ShellKind.PowerShell); e.Add([j]);
    Until(() => Log(e, j).Contains('3'), "first output");
    Check(e.SetJobPaused(j.Id, true), "pause refused"); Same(JobState.Paused, Get(e, j).State, "state");
    Thread.Sleep(400); var before = Log(e, j).Length; Thread.Sleep(1200);
    Same(before, Log(e, j).Length, "output while paused");
    Check(e.SetJobPaused(j.Id, false), "resume refused");
    Until(() => Log(e, j).Length > before, "output after resuming");
    e.Cancel(j.Id); Finish(e, j);
});
Test("a paused job can be cancelled", () =>
{
    using var e = Engine();
    var j = J("ping -n 60 127.0.0.1"); e.Add([j]);
    Until(() => Get(e, j).State == JobState.Running && e.JobByProcess().Count > 1, "start");
    e.SetJobPaused(j.Id, true); e.Cancel(j.Id);
    Same(JobState.Cancelled, Finish(e, j, 8).State, "state");
});
Test("cpu time and peak memory are recorded", () =>
{
    using var e = Engine();
    var j = J("$t=[Diagnostics.Stopwatch]::StartNew(); while($t.ElapsedMilliseconds -lt 700){}", x => x.Shell = ShellKind.PowerShell); e.Add([j]);
    var r = Finish(e, j);
    Check(r.CpuSeconds > 0.5, $"cpu {r.CpuSeconds}"); Check(r.PeakMemory > 10_000_000, $"memory {r.PeakMemory}");
});

// ------------------------------------------------------------ scheduling

Test("order, and one at a time", () =>
{
    using var e = Engine();
    var file = Path.Combine(root, "order.txt");
    var jobs = Enumerable.Range(1, 4).Select(i => J($"echo s{i}>>\"{file}\" & ping -n 2 127.0.0.1 >nul & echo e{i}>>\"{file}\"")).ToList();
    e.SetQueuePaused(true); e.Add(jobs);
    e.Move(jobs[3].Id, -1, true); // last job to the front
    e.SetQueuePaused(false);
    foreach (var j in jobs) Finish(e, j);
    Same("s4 e4 s1 e1 s2 e2 s3 e3", string.Join(' ', File.ReadAllLines(file).Select(l => l.Trim())), "order");
});
Test("slots allow jobs side by side", () =>
{
    using var e = Engine(); e.EditDevice(Device.ThisPcId, d => d.Slots = 3);
    var jobs = Enumerable.Range(0, 4).Select(_ => J("ping -n 3 127.0.0.1 >nul")).ToList(); e.Add(jobs);
    Until(() => e.RunningCount == 3, "three running"); Same(1, e.Jobs().Count(j => j.State == JobState.Queued), "waiting");
    foreach (var j in jobs) Finish(e, j);
});
Test("run after: success continues, failure skips the chain", () =>
{
    using var e = Engine();
    Job a = J("echo a"), b = J("exit 1", j => j.AfterJobId = a.Id), c = J("echo c", j => j.AfterJobId = b.Id), d = J("echo d", j => j.AfterJobId = c.Id);
    e.Add([d, c, b, a]);
    Same(JobState.Succeeded, Finish(e, a).State, "a"); Same(JobState.Failed, Finish(e, b).State, "b");
    Same(JobState.Skipped, Finish(e, c).State, "c"); Same(JobState.Skipped, Finish(e, d).State, "d");
});
Test("circular waiting is refused", () =>
{
    using var e = Engine(); e.SetQueuePaused(true);
    Job a = J("echo a"), b = J("echo b", j => j.AfterJobId = a.Id); e.Add([a, b]);
    a.AfterJobId = b.Id;
    Check(e.Update(a) is not null, "a cycle was accepted");
});
Test("removing an unfinished prerequisite holds the job that needed it", () =>
{
    using var e = Engine(); e.SetQueuePaused(true);
    Job a = J("echo a"), b = J("echo b", j => j.AfterJobId = a.Id); e.Add([a, b]);
    e.Remove([a.Id]); e.SetQueuePaused(false); Thread.Sleep(800);
    Same(JobState.Queued, Get(e, b).State, "state"); Check(Get(e, b).OnHold, "should be on hold");
});
Test("load condition waits, and does not block jobs behind it", () =>
{
    load = new Load(90, 5, 8);
    using var e = Engine();
    Job busy = J("echo gated", j => j.MaxCpu = 50), free = J("echo free"); e.Add([busy, free]);
    Same(JobState.Succeeded, Finish(e, free).State, "job without a condition");
    Thread.Sleep(600); Same(JobState.Queued, Get(e, busy).State, "gated job");
    load = new Load(10, 5, 8);
    Same(JobState.Succeeded, Finish(e, busy, 15).State, "after load drops");
});
Test("retries, then fails", () =>
{
    using var e = Engine();
    var file = Path.Combine(root, "tries.txt");
    var j = J($"echo x>>\"{file}\" & exit 1", x => x.Retries = 1); e.Add([j]);
    var r = Finish(e, j, 15);
    Same(JobState.Failed, r.State, "state"); Same(2, r.Attempt, "attempts"); Same(2, File.ReadAllLines(file).Length, "runs");
});
Test("offline device holds its jobs; start time and hold are respected", () =>
{
    using var e = Engine(); e.SaveDevice(Ssh("away", RemoteOs.Posix)); online["away"] = false;
    Job r = J("echo hi", j => j.DeviceId = "away"), later = J("echo hi", j => j.NotBefore = DateTime.Now.AddSeconds(2)), held = J("echo hi", j => j.OnHold = true);
    e.Add([r, later, held]); Thread.Sleep(900);
    Check(Get(e, r).WaitingFor.Contains("offline"), Get(e, r).WaitingFor); Same(JobState.Queued, Get(e, later).State, "later"); Same("On hold", Get(e, held).WaitingFor, "held");
    Check(e.StartNow(r.Id) is not null, "start now on an offline device should be refused");
    Finish(e, later); Check(e.RemoveDevice("away") is not null, "a device with waiting jobs should not be removable");
});
Test("closing stops jobs; reopening shows them as interrupted and keeps the queue", () =>
{
    var dir = Path.Combine(root, "restart");
    Job a = J("ping -n 60 127.0.0.1"), b = J("echo b");
    List<int> pids;
    using (var e = Engine(dir)) { e.Add([a, b]); Until(() => e.JobByProcess().Count > 1, "start"); pids = [.. e.JobByProcess().Keys]; }
    Check(!pids.Any(Alive), "processes outlived the app");
    using var again = Engine(dir);
    Same(JobState.Interrupted, Get(again, a).State, "running job"); Finish(again, b);
    again.RunAgain(a.Id); Until(() => Get(again, a).State == JobState.Running, "run again"); again.Cancel(a.Id); Finish(again, a);
});
Test("an unreadable queue file is kept, not overwritten", () =>
{
    var dir = Path.Combine(root, "corrupt"); Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "queue.json"), "{ nope");
    using var e = Engine(dir);
    Check(e.StartupWarning is not null, "no warning"); Check(Directory.GetFiles(dir, "*.unreadable-*").Length == 1, "no backup");
});

// ------------------------------------------------------------ other computers, through the stand-in ssh

Test("ssh to Linux: quoting, folder, exit code", () =>
{
    using var e = Engine(); e.SaveDevice(Ssh("posix", RemoteOs.Posix));
    var j = J("x='it'\\''s \"ok\" $HOME'\necho \"$x\"; pwd; echo 'back\\slash'\nexit 6", x => { x.DeviceId = "posix"; x.Shell = ShellKind.Device; x.WorkingDir = "/usr"; });
    e.Add([j]); var r = Finish(e, j); var log = Log(e, j);
    Same(6, r.ExitCode, "exit code; log: " + log);
    Check(log.Contains("it's \"ok\" $HOME") && log.Contains("/usr") && log.Contains("back\\slash") && !log.Contains("__TD_"), log);
});
Test("ssh to Linux: stop reaches the remote process", () =>
{
    using var e = Engine(); e.SaveDevice(Ssh("posix", RemoteOs.Posix));
    var file = Path.Combine(root, "term.txt").Replace('\\', '/');
    var j = J($"trap 'echo stopped > \"{file}\"; exit 1' TERM\necho ready\nwhile :; do sleep 0.2; done", x => { x.DeviceId = "posix"; x.Shell = ShellKind.Device; });
    e.Add([j]); Until(() => Log(e, j).Contains("ready"), "start"); e.Cancel(j.Id);
    var r = Finish(e, j); Same(JobState.Cancelled, r.State, "state"); Check(File.Exists(file), "the remote command never got the stop signal"); Same("You stopped it.", r.Message, "message");
});
Test("ssh to Linux: pause and resume", () =>
{
    using var e = Engine(); e.SaveDevice(Ssh("posix", RemoteOs.Posix));
    var j = J("i=0; while :; do i=$((i+1)); echo $i; sleep 0.2; done", x => { x.DeviceId = "posix"; x.Shell = ShellKind.Device; });
    e.Add([j]); Until(() => Log(e, j).Contains('3'), "start");
    Check(e.SetJobPaused(j.Id, true), "pause refused"); Thread.Sleep(500); var before = Log(e, j).Length; Thread.Sleep(1200); Same(before, Log(e, j).Length, "output while paused");
    Check(e.SetJobPaused(j.Id, false), "resume refused"); Until(() => Log(e, j).Length > before, "output after resuming");
    e.Cancel(j.Id); Finish(e, j);
});
Test("ssh to Windows: cmd and PowerShell", () =>
{
    using var e = Engine(); e.SaveDevice(Ssh("windows", RemoteOs.Windows)); e.EditDevice("windows", d => d.Slots = 2);
    Job c = J("echo \"it's\" %OS%\nexit /b 5", x => { x.DeviceId = "windows"; x.WorkingDir = @"C:\Windows"; }), p = J("Write-Output 'caf\u00e9'; cmd /c exit 8", x => { x.DeviceId = "windows"; x.Shell = ShellKind.PowerShell; });
    e.Add([c, p]);
    Same(5, Finish(e, c).ExitCode, "cmd exit; " + Log(e, c)); Check(Log(e, c).Contains("\"it's\" Windows_NT") && !Log(e, c).Contains("__TD_"), Log(e, c));
    Same(8, Finish(e, p).ExitCode, "PowerShell exit; " + Log(e, p)); Check(Log(e, p).Contains("caf\u00e9"), Log(e, p));
});
Test("ssh failures say what happened", () =>
{
    using var e = Engine(); foreach (var h in new[] { "denied", "drop" }) e.SaveDevice(Ssh(h, RemoteOs.Posix));
    Job a = J("echo a", x => { x.DeviceId = "denied"; x.Shell = ShellKind.Device; }), b = J("echo b", x => { x.DeviceId = "drop"; x.Shell = ShellKind.Device; }); e.Add([a, b]);
    Check(Finish(e, a).Message.StartsWith("Couldn't run it on denied"), Get(e, a).Message); Check(Log(e, a).Contains("Permission denied"), Log(e, a));
    Check(Finish(e, b).Message.StartsWith("Lost the connection"), Get(e, b).Message);
});
Test("connection details can't smuggle in ssh options", () =>
{
    foreach (var (host, user) in new[] { ("-oProxyCommand=calc", ""), ("a b", ""), ("host;calc", ""), ("host", "-x"), ("host", "a b"), ("", "") })
        Check(Launching.CheckSsh(new Device { Host = host, User = user }) is not null, $"accepted '{user}@{host}'");
    foreach (var (host, user) in new[] { ("192.168.1.20", "pi"), ("my-nas.local", ""), ("fe80::1%eth0", "a.b"), ("pc", @"DOMAIN\me") })
        Same(null, Launching.CheckSsh(new Device { Host = host, User = user }), host);
});
Test("argument quoting survives a real program", () =>
{
    foreach (var s in new[] { "plain", "two words", "a\"b", "end\\", "sp ace\\", "\\\\srv\\x \"y\\\"", "", "new\nline", "%PATH% ^ & |" })
    {
        var file = Path.Combine(root, "arg.txt");
        using var p = new ContainedProcess(string.Join(' ', new[] { Environment.ProcessPath!, "-T", "echoarg", file, s }.Select(Launching.Arg)), null, null);
        Check(p.WaitForExit(10000), "hang"); Same(s, File.ReadAllText(file), "argument");
    }
});
Test("device watcher detects systems and reads load", () =>
{
    var devices = new List<Device> { Ssh("posix", RemoteOs.Unknown), Ssh("windows", RemoteOs.Unknown), Ssh("denied", RemoteOs.Unknown) };
    var found = new Dictionary<string, RemoteOs>();
    using var w = new DeviceWatcher(new Tools { Ssh = tools.Ssh, Adb = null }, () => devices, _ => { }, (id, os) => { lock (found) found[id] = os; });
    try { Until(() => w.Status(devices[0]) is { Online: true, Cpu: not null } && w.Status(devices[1]).Online && w.Status(devices[2]).Message.Contains("refused the sign-in"),
        "statuses", 40); }
    catch (Exception e) { throw new Exception(e.Message + " | " + string.Join(" | ", devices.Select(d => $"{d.Name}: {w.Status(d)}"))); }
    Same(RemoteOs.Posix, found["posix"], "posix"); Same(RemoteOs.Windows, found["windows"], "windows");
    foreach (var d in devices.Take(2)) { var s = w.Status(d); Console.WriteLine($"      {d.Name}: {s.System}, CPU {s.Cpu:0}%, memory {s.MemPercent:0}%, up {s.Uptime}"); Check(s.MemPercent is > 5 and < 100, "memory"); }
});

// ------------------------------------------------------------ monitoring, compared with what Windows reports elsewhere

Test("system readings are plausible", () =>
{
    using var m = new MonitorService();
    Until(() => m.History(TimeSpan.FromMinutes(1)).Count >= 3, "three samples");
    var s = m.Latest!;
    Console.WriteLine($"      {m.Cpu.Name}: {m.Cpu.Cores} cores, {m.Cpu.Threads} threads, {s.Cpu:0.0}% at {s.CpuGhz:0.00} GHz; memory {s.MemPercent:0}% of {s.MemTotal / 1e9:0.0} GB");
    foreach (var d in s.Disks) Console.WriteLine($"      {d.Label}: {d.Model}, {d.Active:0.0}% active, {d.ResponseMs:0.0} ms");
    foreach (var n in s.Networks) Console.WriteLine($"      {n.Name}: {n.Adapter}, up {n.SendBps:0} down {n.ReceiveBps:0} B/s, link {n.LinkBps / 1e6} Mbps");
    foreach (var g in s.Gpus) Console.WriteLine($"      {g.Name}: {g.Usage:0.0}%, {g.MemUsed / 1e9:0.00} of {g.MemTotal / 1e9:0.0} GB, {g.Temperature} C, {g.Watts} W; {string.Join(", ", g.Engines.Take(4).Select(x => $"{x.Engine} {x.Usage:0.0}"))}");
    Same(Environment.ProcessorCount, s.Cores.Length, "per-thread readings"); Check(s.CpuGhz is > 0.3 and < 7, "clock"); Check(s.Disks.Count > 0 && s.Disks.All(d => d.Model.Length > 0), "disks");
    Check(m.LastError is null, m.LastError ?? "");
});
Test("process list matches Windows, and CPU use is attributed correctly", () =>
{
    using var burn = Process.Start(new ProcessStartInfo("powershell", "-NoProfile -Command while($true){}") { CreateNoWindow = true, UseShellExecute = false })!;
    try
    {
        using var m = new MonitorService();
        Until(() => m.History(TimeSpan.FromMinutes(1)).Count >= 4, "samples");
        var list = m.Processes; var real = Process.GetProcesses().Length;
        Check(Math.Abs(list.Count - real) < 15, $"{list.Count} processes listed, Windows says {real}");
        var hot = list.Single(p => p.Pid == burn.Id);
        burn.Refresh();
        Console.WriteLine($"      {list.Count} processes, {list.Count(p => p.IsApp)} apps, {list.Count(p => p.Gpu > 0)} using the GPU; one busy thread reads {hot.Cpu:0.0}% (one thread = {100.0 / Environment.ProcessorCount:0.0}%)");
        var thread = 100.0 / Environment.ProcessorCount; Check(hot.Cpu > thread * 0.6 && hot.Cpu < thread * 1.4, $"cpu {hot.Cpu}, one thread is {thread}");
        Check(list.Count(p => p.Path.Length > 0) > list.Count * 0.9, "most processes should have a path");
        Check(hot.Memory > 0 && hot.Memory <= (ulong)burn.WorkingSet64 * 11 / 10, $"memory {hot.Memory} vs working set {burn.WorkingSet64}");
        Check(!list.All(p => p.Suspended), "suspended flag"); ProcessSampler.End(hot); Check(burn.WaitForExit(3000), "end process");
        try { ProcessSampler.End(hot with { CreateTime = 1 }); Check(false, "a stale process entry was accepted"); } catch (Exception x) when (x is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        Check(ProcessSampler.IsCritical(list.First(p => p.Pid == 4)), "System must count as critical");
    }
    finally { if (!burn.HasExited) burn.Kill(); }
});
Test("services, startup apps, users and attached devices", () =>
{
    var services = WindowsServices.List(); Check(services.Count > 100 && services.Any(s => s.Name == "EventLog" && s.Status == "Running" && s.Pid > 0), "services");
    var startup = StartupApps.List(); var users = UserSessions.List(); Check(Environment.GetEnvironmentVariable("CI") is not null || users.Any(u => u.User.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)), "current user");
    Console.WriteLine($"      {services.Count} services, {startup.Count} startup apps ({startup.Count(s => s.Enabled)} on), {users.Count} signed in");
    foreach (var d in AttachedDevices.List()) Console.WriteLine($"      {d.Type}: {d.Name}{(d.Port is null ? "" : " on " + d.Port)}");
});

Console.WriteLine($"\n{passed} passed, {failed} failed");
try { Directory.Delete(root, true); } catch (IOException) { }
return failed == 0 ? 0 : 1;

static int FakeSsh(string[] args)
{
    if (args[1] == "echoarg") { File.WriteAllText(args[2], args[3]); return 0; }
    var at = Array.IndexOf(args, "--");
    if (at < 0 || !args.Contains("BatchMode=yes")) return 99;
    var host = args[at + 1].Split('@')[^1];
    var command = args[at + 2];
    if (host == "denied") { Console.Error.WriteLine("me@denied: Permission denied (publickey,password)."); return 255; }
    if (host == "drop") { Console.WriteLine("__TD_PID=4242\npartial output"); return 255; }
    ProcessStartInfo start;
    if (host == "windows") start = new("cmd.exe") { Arguments = $"/d /s /c \"{command}\"" };
    else { start = new(@"C:\Program Files\Git\bin\bash.exe"); start.ArgumentList.Add("-c"); start.ArgumentList.Add(command); }
    start.UseShellExecute = false;
    using var p = Process.Start(start)!;
    p.WaitForExit();
    return p.ExitCode;
}
