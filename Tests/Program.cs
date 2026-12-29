using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using RigQueue.Core.Monitoring;
using RigQueue.Core.Queue;
using RigQueue.Core.Remote;

// Doubles as a stand-in for ssh.exe: runs the "remote" command through a real shell on this PC, the way sshd would.
if (args.Length > 0 && args[0] == "-T") return FakeSsh(args);
// And for Codex and Claude Code: prints what it was given.
if (args.Length > 0 && args[0] is "exec" or "-p") { Console.OutputEncoding = Encoding.UTF8; foreach (var a in args) Console.WriteLine($"<{a}>"); return 0; }

// And for a program that reserves far more memory than it uses.
if (args is ["reserve"]) { var all = GC.AllocateUninitializedArray<byte>(1500 << 20); all.AsSpan(0, 300 << 20).Fill(7); Thread.Sleep(4000); return all[1] - 7; }

var root = Path.Combine(Path.GetTempPath(), "rigqueue-tests-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);
int passed = 0, failed = 0;
// Give part of a name to run only those tests, or 2/3 to run the second of three equal parts.
var only = args.FirstOrDefault();
var part = only?.Split('/') is [var a1, var a2] && int.TryParse(a1, out var n1) && int.TryParse(a2, out var n2) ? (Index: n1 - 1, Count: n2) : (Index: 0, Count: 1);
if (part.Count > 1) only = null;
var number = 0;

void Test(string name, Action body)
{
    if (only is not null && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) return;
    if (number++ % part.Count != part.Index) return;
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
    new(dir ?? Path.Combine(root, "rigq" + ++dirs), tools, d => new DeviceStatus(online.GetValueOrDefault(d.Id, true), $"{d.Name} is offline"), _ => load);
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
    Check(r.CpuSeconds > 0.5, $"cpu {r.CpuSeconds}"); Check(r.PeakUsed > 10_000_000, $"memory {r.PeakUsed}"); Check(r.PeakReserved > 10_000_000, $"reserved {r.PeakReserved}");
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

// ------------------------------------------------------------ sharing, groups, repeats and limits

Test("jobs that use different things run together, the same thing never", () =>
{
    using var e = Engine();
    Job U(string name, params string[] uses) => J("ping -n 3 127.0.0.1 >nul", j => { j.Name = name; j.Uses = uses; });
    Job g1 = U("g1", "gpu"), g2 = U("g2", "GPU"), em = U("em", "emulator"), both = U("both", "gpu", "emulator"), em2 = U("em2", "emulator"), plain = U("plain"), net = U("net", "net");
    e.Add([g1, g2, em, both, em2, plain, net]);
    Until(() => e.RunningCount == 2, "gpu and emulator side by side");
    Same("g1 em", string.Join(' ', e.Jobs().Where(j => j.IsActive).Select(j => j.Name)), "first pair");
    Check(Get(e, g2).WaitingFor == "Waiting for GPU, which \u201cg1\u201d is using", Get(e, g2).WaitingFor);
    foreach (var j in new[] { g1, g2, em, both, em2, plain, net }) Finish(e, j, 40);
    var all = e.Jobs();
    foreach (var a in all) foreach (var b in all.Where(b => b.Id != a.Id && b.Started < a.Finished && a.Started < b.Finished))
        Check(a.Uses.Length > 0 && b.Uses.Length > 0 && !a.Uses.Intersect(b.Uses, StringComparer.OrdinalIgnoreCase).Any(), $"{a.Name} and {b.Name} ran at the same time");
    Check(Get(e, g2).Started < Get(e, both).Started && Get(e, both).Started < Get(e, em2).Started, "jobs that share something must keep their order");
    Check(Get(e, plain).Started < Get(e, net).Started, "a job behind it took the plain job's turn");
});
Test("at most four different jobs run beside each other", () =>
{
    using var e = Engine();
    var jobs = Enumerable.Range(0, 6).Select(i => J("ping -n 3 127.0.0.1 >nul", j => j.Uses = ["thing " + i])).ToList(); e.Add(jobs);
    Thread.Sleep(1200); Same(4, e.RunningCount, "running"); foreach (var j in jobs) Finish(e, j);
});
Test("groups pause and resume as a whole, also after a restart", () =>
{
    var dir = Path.Combine(root, "groups"); Job a = J("echo a", j => j.Group = "One"), b = J("echo b", j => j.Group = "Two");
    using (var e = Engine(dir)) { e.SetGroupPaused("one", true); e.Add([a, b]); Finish(e, b); Same("One is paused", Get(e, a).WaitingFor, "reason"); Check(!e.HasMoreToDo(), "a paused group is not more to do"); }
    using var again = Engine(dir); Thread.Sleep(700); Same(JobState.Queued, Get(again, a).State, "after a restart"); again.SetGroupPaused("ONE", false); Finish(again, a);
});
Test("repeat rules: reading, writing and the next time", () =>
{
    var now = new DateTime(2026, 5, 15, 21, 0, 0); // a Friday
    foreach (var (text, canonical, next) in new[] { ("every 90m", "every 90m", now.AddMinutes(80)), ("Every 2h", "every 2h", now.AddMinutes(110)), ("every 1440m", "every 1d", now.AddMinutes(1430)), ("daily 2:30", "daily 02:30", now.Date.AddDays(1).AddHours(2.5)),
        ("daily 21:00", "daily 21:00", now.AddDays(1)), ("weekdays 09:00", "weekdays 09:00", now.Date.AddDays(3).AddHours(9)), ("thu, mon 18:00", "mon,thu 18:00", now.Date.AddDays(3).AddHours(18)), ("friday 21:30", "fri 21:30", now.AddMinutes(30)), ("mon,tue,wed,thu,fri 9:00", "weekdays 09:00", now.Date.AddDays(3).AddHours(9)) })
    {
        var rule = RepeatRule.Parse(text) ?? throw new Exception("refused " + text);
        Same(canonical, rule.ToString(), text); Same(canonical, RepeatRule.Parse(rule.ToString())!.ToString(), "again: " + text); Same(next, rule.Next(now.AddMinutes(-10), now), "next: " + text);
    }
    Same(now, RepeatRule.Parse("every 5m")!.Next(now.AddMinutes(-10), now), "an interval that has already passed");
    foreach (var bad in new[] { "", "daily", "every 0m", "every m", "daily 25:00", "someday 10:00", "every 0.5m", "10:00" }) Same(null, RepeatRule.Parse(bad), bad);
});
Test("a repeating job runs again, keeps ten runs, and ends when cancelled", () =>
{
    using var e = Engine();
    Job Waiting() => e.Jobs().Single(j => j.State == JobState.Queued);
    var j = J("echo tick", x => x.Repeat = "daily 02:30"); e.Add([j]);
    Check(Get(e, j).NotBefore is { } at && at > DateTime.Now && at.TimeOfDay == TimeSpan.FromHours(2.5), "first start " + Get(e, j).NotBefore);
    for (var i = 0; i < 12; i++) { var id = Waiting().Id; e.StartNow(id); Until(() => e.Jobs().Any(x => x.State == JobState.Queued && x.Id != id), "the next run"); }
    Same(10, e.Jobs().Count(x => x.State == JobState.Succeeded), "runs kept"); Check(Waiting().NotBefore > DateTime.Now, "next start");
    e.RunAgain(e.Jobs().First(x => x.IsFinished).Id); Until(() => e.Jobs().Count(x => !x.IsFinished) == 1, "the extra run"); Same(1, e.Jobs().Count(x => x.State == JobState.Queued), "one series, not two");
    e.Cancel(Waiting().Id); Thread.Sleep(600); Same(0, e.Jobs().Count(x => !x.IsFinished), "after cancelling"); Check(e.Jobs().Any(x => x.Message.Contains("won't repeat")), "message");
});
Test("a failing or interrupted repeating job still comes back", () =>
{
    var dir = Path.Combine(root, "repeat"); Job bad = J("exit 1", j => j.Repeat = "every 1h"), slow = J("ping -n 60 127.0.0.1", j => j.Repeat = "every 1h");
    using (var e = Engine(dir)) { e.Add([bad, slow]); Until(() => Get(e, slow).State == JobState.Running, "the second one"); Same(JobState.Failed, Get(e, bad).State, "first"); Same(1, e.Jobs().Count(j => j.State == JobState.Queued), "next runs"); }
    using var again = Engine(dir); Same(JobState.Interrupted, Get(again, slow).State, "after reopening"); Same(2, again.Jobs().Count(j => j is { State: JobState.Queued, Repeat: "every 1h" }), "next runs after reopening");
});
Test("memory limit stops a job, and use is recorded", () =>
{
    using var e = Engine();
    Job J2(double gb) => J("$all = @(); 1..30 | % { $all += ,(New-Object byte[] 40MB); Start-Sleep -Milliseconds 100 }", j => { j.Shell = ShellKind.PowerShell; j.MaxMemoryGb = gb; });
    Job greedy = J2(0.5), fine = J2(3); e.Add([greedy, fine]);
    var r = Finish(e, greedy, 40); Same(JobState.Failed, r.State, "state"); Check(r.Message == "Stopped because it reserved more than 0.5 GB of memory.", r.Message);
    Same(JobState.Succeeded, Finish(e, fine, 40).State, "job within its limit");
    var use = e.Usage(fine.Id); Check(use.Count >= 2 && use.Max(p => p.Reserved) > 700e6 && use.Max(p => p.Reserved) <= Get(e, fine).PeakReserved * 1.01, $"{use.Count} readings, {use.Select(p => p.Reserved).DefaultIfEmpty().Max():0}");
    e.Remove([fine.Id]); Same(0, e.Usage(fine.Id).Count, "readings after removing");
});
Test("usage readings: right numbers, limited size", () =>
{
    var t = new UsageTrack(); var start = new DateTime(2026, 1, 1); var file = Path.Combine(root, "x.usage");
    for (var i = 0; i < 20_000; i++) t.Add(start.AddSeconds(i), i * 0.5 * Environment.ProcessorCount, i == 7777 ? 9e9 : 1e9, i == 8888 ? 20e9 : 10e9);
    var p = t.Points(); Check(p.Count is > 250 and < 600, $"{p.Count} points"); Check(p.All(x => Math.Abs(x.Cpu - 50) < 0.5), "cpu"); Same(9e9, p.Max(x => x.Memory), "peak"); Same(20e9, p.Max(x => x.Reserved), "reserved peak"); Check((p[^1].Time - p[0].Time).TotalSeconds > 19_000, "span");
    t.Save(file); var back = UsageTrack.Load(file); Same(p.Count, back.Count, "saved"); Same(p[5].Time, back[5].Time, "time"); Same(p[5].Memory, back[5].Memory, "memory"); Same(p[5].Reserved, back[5].Reserved, "reserved");
    File.WriteAllLines(file, ["2026-01-01T00:00:00.0000000,12.5,3000", "2026-01-01T00:00:01.0000000,13,4000"]); // before version 2.2.1
    var old = UsageTrack.Load(file); Same(2, old.Count, "old readings"); Same(4000.0, old[1].Reserved, "old reserved"); Same(0.0, old[1].Memory, "old memory");
});
Test("memory a job reserves but doesn't touch isn't counted as used", () =>
{
    var dir = Path.Combine(root, "reserve"); using var e = Engine(dir);
    var j = J($"\"{Environment.ProcessPath}\" reserve"); // reserves 1,500 MB and writes to 300 MB of it
    e.Add([j]); var r = Finish(e, j, 40); Same(JobState.Succeeded, r.State, "state");
    Check(r.PeakReserved > 1500e6, $"reserved {r.PeakReserved}"); Check(r.PeakUsed is > 300_000_000 and < 700_000_000, $"used {r.PeakUsed}");
    var use = e.Usage(j.Id); Check(use.Max(p => p.Memory) > 300e6 && use.Max(p => p.Memory) <= r.PeakUsed, $"graph {use.Max(p => p.Memory)}");
});
Test("start times are worked out from earlier runs", () =>
{
    using var e = Engine();
    Job Four() => J("ping -n 5 127.0.0.1 >nul"); Job once = Four(); e.Add([once]); Finish(e, once);
    Job a = Four(), b = Four(), c = Four(), fresh = J("echo never seen"), after = Four(), held = J("ping -n 5 127.0.0.1 >nul", j => j.OnHold = true); var now = DateTime.Now; e.Add([a, b, c, fresh, after, held]);
    var s = e.StartTimes(); double At(Job j) => (s[j.Id] - now).TotalSeconds;
    Check(At(b) is > 3 and < 6 && At(c) is > 7 and < 11 && At(fresh) is > 11 and < 16, $"{At(b):0.0} {At(c):0.0} {At(fresh):0.0}"); Check(!s.ContainsKey(after.Id), "nobody knows how long the new command takes"); Check(!s.ContainsKey(held.Id), "a held job has no time");
    Until(() => Get(e, b).State == JobState.Running, "b"); Check(Math.Abs((Get(e, b).Started!.Value - s[b.Id]).TotalSeconds) < 1.5, "the forecast was off");
});
Test("a long queue is planned quickly", () =>
{
    using var e = Engine(); var once = J("echo x"); e.Add([once]); Finish(e, once); e.SetHold(once.Id, false);
    e.Add([J("ping -n 60 127.0.0.1")]); e.Add(Enumerable.Range(0, 500).Select(i => J("echo x", j => { if (i % 3 > 0) j.Uses = ["t" + i % 5]; })));
    var clock = Stopwatch.StartNew(); for (var i = 0; i < 5; i++) { e.SetHold(Guid.Empty, true); e.StartTimes(); } Check(clock.Elapsed.TotalSeconds < 2, $"{clock.Elapsed.TotalSeconds:0.00} s");
});

// ------------------------------------------------------------ AI apps and the command line

(QueueEngine, RigServer, string) Served()
{
    var dir = Path.Combine(root, "served" + ++dirs);
    var e = Engine(dir);
    return (e, new RigServer(dir, e, new MessageBoard(dir, e, _ => "exit 0"), d => new DeviceStatus(online.GetValueOrDefault(d.Id, true), online.GetValueOrDefault(d.Id, true) ? "" : "offline"), _ => load), dir);
}
JsonObject Ask(string dir, string from, string op, JsonObject? a = null) => RigLink.Send(dir, from, op, a).GetAwaiter().GetResult();
string Refused(string dir, string from, string op, JsonObject? a = null) { try { Ask(dir, from, op, a); } catch (RigException x) { return x.Message; } throw new Exception($"{op} was accepted: {a}"); }
(int Code, string Out, string Err) Rigq(string dir, params string[] a)
{
    StringWriter o = new(), x = new();
    return (CommandLine.Run([.. a, "--data", dir], TextReader.Null, o, x).GetAwaiter().GetResult(), o.ToString(), x.ToString());
}

Test("a list from a program runs back to back, in order, without asking", () =>
{
    var (e, server, dir) = Served(); using var _ = e; using var __ = server;
    JsonObject one(string c) => new() { ["command"] = c };
    var added = Ask(dir, "Claude Code", "add_jobs", new() { ["jobs"] = new JsonArray(one("echo a"), one("exit 1"), one("echo c"), one("echo d")) })["jobs"]!.AsArray();
    Same(4, added.Count, "jobs"); Until(() => e.Jobs().All(j => j.IsFinished), "all to finish");
    var jobs = e.Jobs(); Same("Succeeded Failed Succeeded Succeeded", string.Join(' ', jobs.Select(j => j.State)), "a failure must not stop the rest");
    for (var i = 1; i < 4; i++) { var gap = jobs[i].Started!.Value - jobs[i - 1].Finished!.Value; Check(gap >= TimeSpan.Zero && gap < TimeSpan.FromSeconds(0.5), $"job {i + 1} started {gap.TotalSeconds:0.00} s after the one before"); }
    var chain = Ask(dir, "Claude Code", "add_jobs", new() { ["stop_on_failure"] = true, ["jobs"] = new JsonArray(one("echo a"), one("exit 1"), one("echo c"), one("echo d")) })["jobs"]!.AsArray().Select(j => j!["id"]!.ToString()).ToList();
    Until(() => e.Jobs().All(j => j.IsFinished), "the second list");
    Same("succeeded failed skipped skipped", string.Join(' ', chain.Select(id => Ask(dir, "x", "get_job", new() { ["job"] = id })["status"])), "stop on failure");
    var why = Refused(dir, "x", "add_jobs", new() { ["jobs"] = new JsonArray(one("echo a"), new JsonObject { ["command"] = "x", ["device"] = "toaster" }) });
    Check(why.Contains("Nothing was added. Job 2 of 2") && e.Jobs().Count == 8, why); Refused(dir, "x", "add_jobs", new() { ["jobs"] = new JsonArray() }); Refused(dir, "x", "add_jobs", new() { ["jobs"] = "echo" });
});
Test("with approval on, a job from a program waits for it, then runs", () =>
{
    var (e, server, dir) = Served(); using var _ = e; using var __ = server; e.ApproveFirst = true;
    var id = Ask(dir, "Claude Code", "add_job", new() { ["command"] = "echo from outside", ["name"] = "hello" })["id"]!.ToString();
    Thread.Sleep(1200);
    var job = e.Jobs().Single();
    Same(JobState.Queued, job.State, "state before approval"); Same("Claude Code", job.AddedBy, "source");
    Check(e.StartNow(job.Id) is not null && e.Jobs().Single().State == JobState.Queued, "Start now went around the approval");
    e.SetHold(job.Id, true); e.SetHold(job.Id, false); e.Update(job); e.Update(new Job { Id = job.Id, Name = "x", Command = "echo edited" }); Thread.Sleep(700);
    Same(JobState.Queued, e.Jobs().Single().State, "after hold, release and edit"); Same("Claude Code", e.Jobs().Single().AddedBy, "source after edit");
    e.Approve([job.Id]); Finish(e, job);
    var done = Ask(dir, "Claude Code", "get_job", new() { ["job"] = id });
    Same("succeeded", done["status"]!.ToString(), "status"); Same("edited", done["output"]!.ToString().Trim(), "output"); Same(0, done["exit_code"]!.GetValue<int>(), "exit code");
    Same("needs approval", Ask(dir, "Claude Code", "control_job", new() { ["job"] = id, ["action"] = "run_again" })["status"]!.ToString(), "running it again");
});
Test("approval survives a restart, and declining tells the program", () =>
{
    var (e, server, dir) = Served(); e.ApproveFirst = true;
    var id = Ask(dir, "Codex", "add_job", new() { ["command"] = "echo x" })["id"]!.ToString();
    server.Dispose(); e.Dispose();
    using var again = Engine(dir); using var server2 = new RigServer(dir, again, new MessageBoard(dir, again, _ => "exit 0"), _ => new DeviceStatus(true, ""), _ => load);
    Thread.Sleep(900); Check(again.Jobs().Single() is { State: JobState.Queued, NeedsApproval: true }, "it lost its approval flag");
    again.Decline([again.Jobs().Single().Id]);
    var job = Ask(dir, "Codex", "get_job", new() { ["job"] = id });
    Same("cancelled", job["status"]!.ToString(), "status"); Check(job["message"]!.ToString().Contains("person using this PC declined"), job["message"]!.ToString());
});
Test("with approval on, a program can only change its own jobs", () =>
{
    var (e, server, dir) = Served(); using var _ = e; using var __ = server; e.ApproveFirst = true;
    var mine = J("ping -n 60 127.0.0.1 >nul"); e.Add([mine]); Until(() => Get(e, mine).State == JobState.Running, "start");
    JsonObject cancel() => new() { ["job"] = mine.Id.ToString(), ["action"] = "cancel" };
    Check(Refused(dir, "Codex", "control_job", cancel()).Contains("wasn't added by"), "reason");
    e.ApproveFirst = false;
    Ask(dir, "Codex", "control_job", cancel()); Same("Codex stopped it.", Finish(e, mine).Message, "message");
    var id = Ask(dir, "Codex", "add_job", new() { ["command"] = "exit 3" })["id"]!.ToString();
    Until(() => Ask(dir, "Codex", "get_job", new() { ["job"] = id })["status"]!.ToString() == "failed", "a job to run by itself");
    e.ApproveFirst = true;
    Same("needs approval", Ask(dir, "Codex", "add_job", new() { ["command"] = "echo" })["status"]!.ToString(), "after turning approval on again");
    e.OutsideAccess = false; Check(Refused(dir, "Codex", "list_jobs").Contains("turned off"), "access switch");
});
Test("bad requests are refused with a reason", () =>
{
    var (e, server, dir) = Served(); using var _ = e; using var __ = server;
    e.SaveDevice(Ssh("nas", RemoteOs.Posix));
    void No(string expect, JsonObject a) { var why = Refused(dir, "x", "add_job", a); Check(why.Contains(expect), $"{a} gave: {why}"); }
    No("command is missing", []); No("command is missing", new() { ["command"] = "  " });
    No("invisible", new() { ["command"] = "echo safe\u202E" }); No("invisible", new() { ["command"] = "echo a\bb" });
    No("no device called", new() { ["command"] = "x", ["device"] = "toaster" }); No("can't use the shell", new() { ["command"] = "x", ["device"] = "nas", ["shell"] = "cmd" });
    No("whole path", new() { ["command"] = "x", ["folder"] = "src" }); No("doesn't exist", new() { ["command"] = "x", ["folder"] = @"C:\no\such" });
    No("no job with the id", new() { ["command"] = "x", ["after_job"] = "deadbeef" }); No("must be a number", new() { ["command"] = "x", ["max_cpu_percent"] = "lots" });
    No("must be a number", new() { ["command"] = "x", ["retries"] = 101 }); No("no setting called", new() { ["command"] = "x", ["max_cpu"] = 50 }); No("must be text", new() { ["command"] = new JsonArray("a") });
    No("isn't a start time", new() { ["command"] = "x", ["start_at"] = "soon" }); No("already passed", new() { ["command"] = "x", ["start_at"] = "2020-01-01T10:00" });
    Same(0, e.Jobs().Count, "nothing should have been added"); e.SetQueuePaused(true);
    for (var i = 0; i < 500; i++) Ask(dir, "x", "add_job", new() { ["command"] = "echo " + i });
    No("at most 500", new() { ["command"] = "one more" });
    using var raw = new System.IO.Pipes.NamedPipeClientStream(".", RigLink.Key(dir), System.IO.Pipes.PipeDirection.InOut); raw.Connect(2000);
    raw.Write("not json\n"u8); Check(new StreamReader(raw).ReadLine()!.Contains("error"), "garbage"); Ask(dir, "x", "list_devices");
});
Test("programs can use groups, uses, repeats and memory limits", () =>
{
    var (e, server, dir) = Served(); using var _ = e; using var __ = server; e.SaveDevice(Ssh("nas", RemoteOs.Posix)); e.SetQueuePaused(true);
    JsonObject one(string more) => JsonNode.Parse($$"""{"command":"echo hi"{{more}} }""")!.AsObject();
    var added = Ask(dir, "Codex", "add_jobs", new() { ["group"] = "Site", ["jobs"] = new JsonArray(one(""), one(""","group":"Other","uses":["gpu","GPU"," port 80 "],"max_memory_gb":2"""), one(""","repeat":"Weekdays 9:00" """)) })["jobs"]!.AsArray();
    Same("Site Other Site", string.Join(' ', added.Select(j => j!["group"])), "groups"); Same("gpu,port 80", string.Join(',', e.Jobs()[1].Uses), "uses"); Same("weekdays 09:00", added[2]!["repeat"]!.ToString(), "repeat"); Same(2.0, e.Jobs()[1].MaxMemoryGb, "limit");
    void No(string expect, JsonObject a, string op = "add_job") { var why = Refused(dir, "x", op, a); Check(why.Contains(expect), $"{a} gave: {why}"); }
    No("isn't a way to repeat", one(""","repeat":"often" """)); No("only works for commands that run on this PC", one(""","device":"nas","max_memory_gb":1""")); No("can't also wait", one($$""","repeat":"every 1h","after_job":"{{added[0]!["id"]}}" """)); No("list of words", one(""","uses":[["a"]]"""));
    No("Job 2 of 2", new() { ["stop_on_failure"] = true, ["jobs"] = new JsonArray(one(""), one(""","repeat":"every 1h" """)) }, "add_jobs"); Same(3, e.Jobs().Count, "nothing more should have been added");
    e.SetQueuePaused(false); Same(0, Rigq(dir, "pause-group", "nowhere").Code == 1 ? 0 : 1, "unknown group");
    var add = Rigq(dir, "add", "echo cli", "--group", "site", "--uses", "a, b", "--max-memory", "1.5", "--at", "+1h"); Same(0, add.Code, add.Err); Same("a b", string.Join(' ', e.Jobs()[^1].Uses), "uses from the command line");
    Check(Rigq(dir, "pause-group", "SITE").Out.StartsWith("Site is paused"), "pause"); Same("Site", e.PausedGroups().Single(), "paused"); Check(Rigq(dir, "list", "--group", "Site").Out.Contains("Site is paused"), "reason"); Check(!Rigq(dir, "list", "--all", "--group", "Site").Out.Contains("Other"), "filter");
    Same(0, Rigq(dir, "resume-group", "site").Code, "resume"); Same(0, e.PausedGroups().Count, "resumed");
    e.ApproveFirst = true; No("while the approval setting", new() { ["group"] = "Site", ["action"] = "pause" }, "control_group");
});
Test("start times", () =>
{
    var now = new DateTime(2026, 5, 10, 21, 0, 0);
    foreach (var (text, want) in new[] { ("22:30", now.Date.AddHours(22.5)), ("7:05", now.Date.AddDays(1).AddHours(7).AddMinutes(5)), ("+90m", now.AddMinutes(90)), ("+2H", now.AddHours(2)), ("+1.5d", now.AddHours(36)), ("2026-05-12T08:00", new DateTime(2026, 5, 12, 8, 0, 0)), ("2026-05-12 08:00:30", new DateTime(2026, 5, 12, 8, 0, 30)) })
        Same(want, RigServer.ReadTime(text, now), text);
});
Test("only this account, on this PC, may connect", () =>
{
    var (e, server, dir) = Served(); using var _ = e; using var __ = server;
    using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", RigLink.Key(dir), System.IO.Pipes.PipeDirection.InOut); pipe.Connect(3000);
    var rules = System.IO.Pipes.PipesAclExtensions.GetAccessControl(pipe).GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access | System.Security.AccessControl.AccessControlSections.Owner);
    using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
    Console.WriteLine("      " + rules.Replace(me.User!.Value, "<me>"));
    Check(rules.Contains(";;;NU)") && System.Text.RegularExpressions.Regex.Matches(rules, @"\(A;").Count == 1 && rules.StartsWith("O:"), rules);
});
Test("command line: add, list, wait, exit code", () =>
{
    var (e, server, dir) = Served(); using var _ = e; using var __ = server;
    Same(1, Rigq(Path.Combine(root, "nobody"), "list").Code, "exit code with no app"); Check(Rigq(Path.Combine(root, "nobody"), "list").Err.Contains("isn't open"), "message with no app");
    var add = Rigq(dir, "add", "echo caf\u00e9 & exit 5", "--name", "t 1", "--at", "+1s"); Same(0, add.Code, add.Err); Check(add.Out.Contains("waiting: t 1"), add.Out);
    var id = add.Out[..8]; var job = e.Jobs().Single();
    Same(Environment.CurrentDirectory, job.WorkingDir, "current folder"); Check(Rigq(dir, "list").Out.Contains(id), "list");
    var wait = Rigq(dir, "wait", id); Same(5, wait.Code, "exit code"); Check(wait.Out.Contains("caf\u00e9"), wait.Out);
    Check(Rigq(dir, "add", "npm", "test").Err.Contains("in quotes"), "unquoted command"); Check(Rigq(dir, "add", "x", "--nmae", "y").Err.Contains("--nmae"), "misspelled option"); Same(0, Rigq(dir, "devices").Code, "devices");
    Same(1, e.Jobs().Count, "jobs");
});
Test("a program that antivirus runs twice does its work once", () =>
{
    var (e, server, dir) = Served(); using var _ = e; using var __ = server; e.SetQueuePaused(true);
    using var gone = Process.Start(new ProcessStartInfo("cmd", "/c exit") { CreateNoWindow = true })!; gone.WaitForExit(); var alive = Environment.ProcessId;
    string Add(int pid, int parent, long started, string command = "echo x") => RigLink.Send(dir, "x", "add_job", new() { ["command"] = command }, new() { ["client"] = new JsonObject { ["pid"] = pid, ["parent"] = parent, ["started"] = started } }).GetAwaiter().GetResult()["id"]!.ToString();
    var copy = Add(gone.Id, 7, 200); Same(copy, Add(alive, 7, 100), "the original gets the copy's answer"); Same(1, e.Jobs().Count, "one job");
    Add(alive, 7, 100); Same(2, e.Jobs().Count, "only once"); Add(alive, 7, 300); Same(3, e.Jobs().Count, "a later run counts");
    Add(gone.Id, 8, 200); Add(alive, 9, 100); Add(alive, 8, 100, "echo y"); Same(6, e.Jobs().Count, "another parent, another command"); Add(alive, 10, 200); Add(alive, 10, 100); Same(8, e.Jobs().Count, "two at the same time");
    var me = TrialRun.Me(); using var self = Process.GetCurrentProcess(); Same(self.Id, me["pid"]!.GetValue<int>(), "pid"); Check(me["parent"]!.GetValue<int>() > 0, "parent");
});
Test("a Task Deck queue moves over once Task Deck is closed", () =>
{
    string old = Path.Combine(root, "TaskDeck"), now = Path.Combine(root, "RigQueue");
    Check(RigLink.TakeOver(old, now) && !Directory.Exists(now), "nothing to move");
    Job job = J("echo hi", j => j.Name = "from before"); using (var e = Engine(old)) { e.SetQueuePaused(true); e.Add([job]); }
    File.WriteAllText(Path.Combine(old, "logs", "a.log"), "output");
    using (new Mutex(false, RigLink.Key(old, "TaskDeck-"))) Check(!RigLink.TakeOver(old, now) && Directory.Exists(old) && !Directory.Exists(now), "must not move while Task Deck is open");
    Check(RigLink.TakeOver(old, now) && !Directory.Exists(old) && File.Exists(Path.Combine(now, "logs", "a.log")), "moved");
    using (var e = Engine(now)) { Same("from before", Get(e, job).Name, "job"); Check(e.QueuePaused, "still paused"); }
    Directory.CreateDirectory(old); File.WriteAllText(Path.Combine(old, "queue.json"), "{}");
    Check(RigLink.TakeOver(old, now) && Directory.Exists(old), "an existing RigQueue queue is never replaced");
});

Test("everything the MCP server needs is read at the start", () =>
{
    Check(Preload.Everything(typeof(McpServer).Assembly) > 10, "parts"); var late = new List<string>();
    var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name).ToHashSet();
    foreach (var name in typeof(McpServer).Assembly.GetReferencedAssemblies()) if (!loaded.Contains(name.Name)) late.Add(name.Name!);
    Same("", string.Join(' ', late), "not read yet");
});
Test("MCP: a whole conversation", () =>
{
    var (e, server, dir) = Served(); using var _ = e; using var __ = server;
    using var toServer = new System.IO.Pipes.AnonymousPipeServerStream(); using var fromServer = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In);
    var input = new StreamReader(new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, toServer.ClientSafePipeHandle)); var output = new StreamWriter(new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.Out, fromServer.ClientSafePipeHandle));
    var run = new McpServer(dir, null, input, output).Run();
    var read = new StreamReader(fromServer); var next = 0;
    void Send(string s) { toServer.Write(Encoding.UTF8.GetBytes(s + "\n")); toServer.Flush(); }
    JsonObject Next() { var t = read.ReadLineAsync(); Check(t.Wait(15000), "no answer"); return JsonNode.Parse(t.Result!)!.AsObject(); }
    JsonObject Call(string method, string p) { Send($$"""{"jsonrpc":"2.0","id":{{++next}},"method":"{{method}}","params":{{p}} }"""); var r = Next(); Same(next, r["id"]!.GetValue<int>(), "id"); return r; }
    var hello = Call("initialize", """{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"claude-code","version":"1"}}""")["result"]!;
    Same("2025-06-18", hello["protocolVersion"]!.ToString(), "version");
    Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""); // must not be answered
    e.SetQueuePaused(true);
    var tools = Call("tools/list", "{}")["result"]!["tools"]!.AsArray(); Same("add_jobs list_jobs get_job control_job control_group list_devices post_message read_messages", string.Join(' ', tools.Select(t => t!["name"])), "tools");
    var added = Call("tools/call", """{"name":"add_jobs","arguments":{"jobs":[{"command":"echo one\necho two","retries":1}]}}""")["result"]!;
    Same(false, added["isError"]!.GetValue<bool>(), added.ToString()); var id = JsonNode.Parse(added["content"]![0]!["text"]!.ToString())!["jobs"]![0]!["id"]!.ToString();
    Same("Claude Code", e.Jobs().Single().AddedBy, "name"); Same(1, e.Jobs().Single().Retries, "retries");
    // Waiting for one job must not block anything else.
    Send($$$"""{"jsonrpc":"2.0","id":"w","method":"tools/call","params":{"name":"get_job","arguments":{"job":"{{{id}}}","wait_seconds":20} } }"""); Call("ping", "{}");
    e.SetQueuePaused(false); var waited = Next(); Same("w", waited["id"]!.ToString(), "id"); Check(waited.ToString().Contains("succeeded") && waited.ToString().Contains("two"), waited.ToString());
    Check(Call("tools/call", """{"name":"nope"}""")["result"]!["isError"]!.GetValue<bool>(), "unknown tool"); Same(-32601, Call("nope", "{}")["error"]!["code"]!.GetValue<int>(), "unknown method");
    Send("{ nope"); Same(-32700, Next()["error"]!["code"]!.GetValue<int>(), "bad JSON");
    toServer.Dispose(); Check(run.Wait(5000), "it should stop when the AI app closes");
});

// ------------------------------------------------------------ messages between apps

(QueueEngine, MessageBoard, RigServer, string) Talking(Func<WakeRule, string>? command = null)
{
    var dir = Path.Combine(root, "talking" + ++dirs);
    var e = Engine(dir); var board = new MessageBoard(dir, e, command ?? (_ => "exit 0"));
    return (e, board, new RigServer(dir, e, board, _ => new DeviceStatus(true, ""), _ => load), dir);
}
// One connection of an AI app, which is what an open chat has.
Func<string, string, JsonObject> Chat(string dir, string app)
{
    var toServer = new System.IO.Pipes.AnonymousPipeServerStream(); var fromServer = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In);
    _ = new McpServer(dir, app, new StreamReader(new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, toServer.ClientSafePipeHandle)), new StreamWriter(new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.Out, fromServer.ClientSafePipeHandle))).Run();
    var read = new StreamReader(fromServer);
    return (tool, a) =>
    {
        toServer.Write(Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{tool}}","arguments":{{a}} } }""" + "\n")); toServer.Flush();
        var line = read.ReadLineAsync(); Check(line.Wait(15000), "no answer"); var r = JsonNode.Parse(line.Result!)!["result"]!; var text = r["content"]![0]!["text"]!.ToString();
        return r["isError"]!.GetValue<bool>() ? new() { ["error"] = text } : JsonNode.Parse(text)!.AsObject();
    };
}
string Texts(JsonObject r) => r["messages"] is JsonArray list ? string.Join('|', list.Select(m => m!["text"])) : r.ToString();

Test("messages: two apps talk, each sees what is new to it once", () =>
{
    var (e, board, server, dir) = Talking(); using var _ = e; using var __ = server;
    var claude = Chat(dir, "Claude Code"); var codex = Chat(dir, "Codex");
    var sent = claude("post_message", """{"project":"Suite","to":"garden","text":"The PC is yours"}"""); Same(1, sent["id"]!.GetValue<int>(), sent.ToString()); Check(sent["warning"]!.ToString().Contains("doesn't know anyone called garden"), sent.ToString());
    claude("post_message", """{"project":"Suite","text":"To all"}"""); claude("post_message", """{"project":"Suite","to":"Other","text":"Not for you"}""");
    codex("add_jobs", """{"group":"Garden","jobs":[{"command":"echo x"}]}""");
    Check(codex("list_jobs", "{}")["new_messages"]!.ToString().Contains("2 for Garden"), "told about unread ones");
    var got = codex("read_messages", """{"project":"Garden"}"""); Same("The PC is yours|To all", Texts(got), "first read"); Same("Claude Code Suite", $"{got["messages"]![0]!["from"]} {got["messages"]![0]!["project"]}", "sender"); Check(got["read_to"] is null, "inner detail shown");
    Same("", Texts(codex("read_messages", """{"project":"garden"}""")), "second read"); Check(codex("list_jobs", "{}")["new_messages"] is null, "nothing unread any more");
    Same("Suite", codex("post_message", """{"project":"Garden","reply_to":1,"text":"Thanks"}""")["to"]!.ToString(), "an answer goes back to the project");
    var back = claude("read_messages", """{"project":"Suite"}"""); Same("Thanks", Texts(back), "answer, without its own messages"); Same("The PC is yours", back["messages"]![0]!["reply_to"]!["text"]!.ToString(), "what it answers");
    var history = claude("read_messages", """{"project":"Suite","include_read":true}"""); Same("The PC is yours|To all|Not for you|Thanks", Texts(history), "history"); Same(true, history["messages"]![0]!["yours"]!.GetValue<bool>(), "yours");
    // Another chat of the same app is somebody else.
    Same("To all", Texts(Chat(dir, "Claude Code")("read_messages", """{"project":"Site"}""")), "a second chat");
});
Test("messages: waiting ends when an answer arrives, not at one's own", () =>
{
    var (e, board, server, dir) = Talking(); using var _ = e; using var __ = server; var claude = Chat(dir, "Claude Code"); var codex = Chat(dir, "Codex");
    var clock = Stopwatch.StartNew(); Same("", Texts(claude("read_messages", """{"project":"A","wait_seconds":1}""")), "nothing"); Check(clock.Elapsed.TotalSeconds is > 0.9 and < 4, $"waited {clock.Elapsed}");
    var waiting = Task.Run(() => claude("read_messages", """{"project":"A","wait_seconds":12}""")); Thread.Sleep(600);
    codex("post_message", """{"project":"B","to":"C","text":"for C"}"""); Thread.Sleep(900); Check(!waiting.IsCompleted, "a message for someone else ended the wait");
    codex("post_message", """{"project":"B","to":"A","text":"for A"}"""); Check(waiting.Wait(4000), "still waiting"); Same("for A", Texts(waiting.Result), "message");
});
Test("messages: long lists come in parts, none is lost", () =>
{
    var (e, board, server, dir) = Talking(); using var _ = e; using var __ = server; var codex = Chat(dir, "Codex");
    for (var i = 1; i <= 45; i++) board.Post(new Message { FromPerson = true, Text = i.ToString() });
    var all = new List<string>(); for (var i = 0; i < 4; i++) all.AddRange(codex("read_messages", """{"project":"A"}""")["messages"]!.AsArray().Select(m => m!["text"]!.ToString()));
    Same(string.Join(' ', Enumerable.Range(1, 45)), string.Join(' ', all), "all of them in order");
    for (var i = 0; i < 10; i++) board.Post(new Message { FromPerson = true, Text = new string('x', 4000) });
    var big = codex("read_messages", """{"project":"A"}"""); Same(7, big["messages"]!.AsArray().Count, "big ones at once"); Check(big["more"]!.ToString().StartsWith("3 more"), "more"); Same(3, codex("read_messages", """{"project":"A"}""")["messages"]!.AsArray().Count, "the rest");
});
Test("messages: limits, refusals, and nobody can pass for the person", () =>
{
    var (e, board, server, dir) = Talking(); using var _ = e; using var __ = server;
    void No(string expect, JsonObject a, string op = "post_message") { var why = Refused(dir, "x", op, a); Check(why.Contains(expect), $"{a} gave: {why}"); }
    No("project is missing", new() { ["text"] = "x" }); No("text is missing", new() { ["project"] = "A", ["text"] = " \u202E " }); No("at most 4000", new() { ["project"] = "A", ["text"] = new string('x', 4001) });
    No("no message 9", new() { ["project"] = "A", ["text"] = "x", ["reply_to"] = 9 }); No("no setting called", new() { ["project"] = "A", ["text"] = "x", ["form_person"] = true }); No("project is missing", [], "read_messages");
    Ask(dir, "The Person Using This PC", "post_message", new() { ["project"] = "A", ["text"] = "a\u202Eb\u0007c" }); var m = board.Messages().Single(); Same("Unnamed program", m.From, "name"); Same("abc", m.Text, "hidden characters"); Check(!m.FromPerson, "person");
    board.Post(new Message { FromPerson = true, Text = "hello" }); Same(MessageBoard.Person, Ask(dir, "x", "post_message", new() { ["project"] = "A", ["reply_to"] = 2, ["text"] = "hi" })["to"]!.ToString(), "answer to the person");
    Same(2, board.Unseen, "not seen by the person yet"); board.MarkSeen(); Same(0, board.Unseen, "seen");
    for (var i = 0; i < 58; i++) Ask(dir, "x", "post_message", new() { ["project"] = "A", ["text"] = "x" });
    No("at most 60 messages an hour", new() { ["project"] = "A", ["text"] = "x" }); board.Post(new Message { FromPerson = true, Text = "the person still can" });
    e.OutsideAccess = false; No("turned off", new() { ["project"] = "A" }, "read_messages");
    var again = new MessageBoard(dir, e, _ => ""); Same(62, again.Messages().Count, "kept"); again.Clear(); again.Post(new Message { FromPerson = true, Text = "x" }); Same(63, new MessageBoard(dir, e, _ => "").Messages().Single().Id, "ids are never used twice");
    File.WriteAllText(Path.Combine(dir, "messages.json"), "{ nope"); Same(0, new MessageBoard(dir, e, _ => "").Messages().Count, "unreadable file"); Check(Directory.GetFiles(dir, "messages.json.unreadable-*").Length == 1, "it is kept");
});
Test("messages: starting an app only when set up, and only so often", () =>
{
    var broken = false; var (e, board, server, dir) = Talking(r => broken ? throw new RigException("Not found.") : $"echo {r.Name}"); using var _ = e; using var __ = server; e.SetQueuePaused(true);
    string Say(string to, string project = "Suite", string from = "Claude Code") => Ask(dir, from, "post_message", new() { ["project"] = project, ["to"] = to, ["text"] = "x" })["delivery"]!.ToString();
    void Emptied() => e.Remove(e.Jobs().Select(j => j.Id));
    board.SaveRule(new WakeRule { Name = "Garden", App = WakeApp.Codex, Folder = root }); Check(!board.WakeOn, "it must be off at first");
    Check(Say("Garden").Contains("nobody is started"), "off"); Same(0, e.Jobs().Count, "off: jobs");
    board.WakeOn = true; board.WakesPerDay = 3;
    Say("Other"); Say(""); Say("garden", "Garden"); Check(e.Jobs().Count == 0, "only for that name, and not by itself");
    Same("Codex is in the queue to read it.", Say("garden"), "started"); var job = e.Jobs().Single(); Same("echo Garden", job.Command, "command"); Same("Claude Code", job.AddedBy, "added by"); Same(15.0, job.TimeoutMinutes, "time limit");
    Check(Say("Garden").Contains("already in the queue"), "second message"); Same(1, e.Jobs().Count, "one start reads both");
    Emptied(); Say("Garden"); Emptied(); e.ApproveFirst = true; Say("Garden"); Check(e.Jobs().Single().NeedsApproval, "approval"); Emptied();
    Check(Say("Garden").Contains("the limit the person set"), "limit"); Same(0, e.Jobs().Count, "limit: jobs"); Same(3, new MessageBoard(dir, e, _ => "").WakesToday, "counted after a restart");
    board.WakesPerDay = 9; broken = true; Check(Say("Garden").Contains("couldn't be started. Not found."), "problem"); Same(3, board.WakesToday, "a failed start doesn't count");
    board.RemoveRule("garden"); Check(Say("Garden").Contains("nobody is started"), "removed");
});
Test("messages: the command that starts an app", () =>
{
    var rigq = Path.Combine(root, "it's here", "rigq.exe"); Directory.CreateDirectory(Path.GetDirectoryName(rigq)!); File.WriteAllText(rigq, ""); var dir = Path.Combine(root, "o'data"); Directory.CreateDirectory(dir);
    // Run each for real, with a stand-in that prints what it was given.
    string Try(WakeRule rule) { using var e = Engine(); var j = J(WakeCommand.Build(rule, rigq, dir, _ => Environment.ProcessPath), j => j.Shell = ShellKind.PowerShell); e.Add([j]); Same(JobState.Succeeded, Finish(e, j).State, Log(e, j)); return Log(e, j).ReplaceLineEndings("\n"); }
    var codex = Try(new WakeRule { Name = "Bob's $x; site", App = WakeApp.Codex, Chat = "My \u2019chat", Folder = root });
    Check(codex.StartsWith("<exec>\n<fork>\n") && codex.Contains("\n<My \u2019chat>\n<RigQueue started you") && codex.Contains("message for Bob's $x; site.") && codex.Contains("sandbox_mode='''read-only'''") && codex.Contains($"command='''{rigq}'''") && !codex.Contains("add_jobs"), codex);
    var claude = Try(new WakeRule { Name = "A", App = WakeApp.ClaudeCode, Folder = root }); Check(claude.StartsWith("<-p>\n<RigQueue started you") && claude.Contains("<Read,Grep,Glob>") && !claude.Contains("--resume") && !claude.Contains("add_jobs"), claude);
    Same(rigq, JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "claude-messages.json")))!["mcpServers"]!["rigqueue"]!["command"]!.ToString(), "settings file");
    foreach (var bad in new[] { new WakeRule { Folder = root }, new WakeRule { Name = "A", Folder = "src" }, new WakeRule { Name = "A", Folder = root, Chat = "--yolo" }, new WakeRule { Name = "a\"b", Folder = root } }) Check(WakeCommand.Problem(bad) is not null, $"accepted: {bad.Name} {bad.Chat} {bad.Folder}");
});
Test("messages: command line", () =>
{
    var (e, board, server, dir) = Talking(); using var _ = e; using var __ = server;
    var post = Rigq(dir, "post", "Tests are done", "--to", "Garden", "--project", "Suite"); Same(0, post.Code, post.Err); Check(post.Out.StartsWith("1  to Garden"), post.Out);
    Rigq(dir, "post", "Fine", "--reply", "1", "--project", "Garden"); Same("Suite", board.Messages()[1].To, "answer");
    var list = Rigq(dir, "messages").Out; Check(list.Contains("Command line (Suite) to Garden\nTests are done") && list.Contains("answering 1\nFine"), list);
    Check(!Rigq(dir, "messages", "--after", "1").Out.Contains("Tests are done"), "after"); Check(Rigq(dir, "messages", "--project", "Nobody").Out.StartsWith("No messages"), "project"); Check(Rigq(dir, "post", "two", "words").Err.Contains("in quotes"), "quotes");
    var waiting = Task.Run(() => Rigq(dir, "messages", "--wait")); Thread.Sleep(700); Check(!waiting.IsCompleted, "old messages ended the wait"); board.Post(new Message { FromPerson = true, Text = "new" }); Check(waiting.Wait(5000) && waiting.Result.Out.Contains("new"), "wait");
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
Test("the parts of the memory in use add up", () =>
{
    var made = new SystemSample { MemTotal = 1000, MemAvailable = 200, ProgramMemory = 500, WindowsMemory = 100, FileMemory = 50 };
    Same(150UL, made.OtherMemory, "what is left"); Same(0UL, (made with { ProgramMemory = 900 }).OtherMemory, "parts read a moment later can come to more than the total");
    using var m = new MonitorService();
    Until(() => m.History(TimeSpan.FromMinutes(1)).Count >= 2, "samples");
    var s = m.Latest!;
    Console.WriteLine($"      {s.MemUsed / 1e9:0.0} GB in use: programs {s.ProgramMemory / 1e9:0.0}, Windows {s.WindowsMemory / 1e9:0.0}, files {s.FileMemory / 1e9:0.0}, other {s.OtherMemory / 1e9:0.0}");
    Check(s.ProgramMemory > 0 && s.FileMemory > 0, "every part should have a reading");
    Check(s.WindowsMemory > s.NonPagedPool * 0.9 && s.WindowsMemory < s.MemUsed / 2, $"Windows {s.WindowsMemory}, non-paged pool {s.NonPagedPool}");
    var sum = s.ProgramMemory + s.WindowsMemory + s.FileMemory + s.OtherMemory;
    Check(sum >= s.MemUsed && sum < s.MemUsed * 1.03, $"the parts come to {sum}, in use is {s.MemUsed}");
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
        Check(Math.Abs((long)hot.Reserved - burn.PrivateMemorySize64) < 20 << 20, $"reserved {hot.Reserved}, Windows says {burn.PrivateMemorySize64}");
        Check(!list.All(p => p.Suspended), "suspended flag"); ProcessSampler.End(hot); Check(burn.WaitForExit(3000), "end process");
        try { ProcessSampler.End(hot with { CreateTime = 1 }); Check(false, "a stale process entry was accepted"); } catch (Exception x) when (x is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        Check(ProcessSampler.IsCritical(list.First(p => p.Pid == 4)), "System must count as critical");
    }
    finally { if (!burn.HasExited) burn.Kill(); }
});
Test("suggestions: only quiet programs that nothing else needs", () =>
{
    const string me = "me";
    ProcessSample P(int pid, string name, int parent = 4, string? path = null, ulong mb = 100, double quiet = 20, bool window = false, string user = me, long created = 0) => new()
    {
        Pid = pid, ParentPid = parent, CreateTime = created == 0 ? pid : created, Name = name, Description = name, Path = path ?? $@"C:\Tools\{name}", User = user, SessionId = 1, IsApp = window, WindowTitle = "",
        Suspended = false, Cpu = 0, Memory = 0, Reserved = mb << 20, IoBps = 0, Gpu = 0, GpuMemory = 0, Threads = 1, Handles = 1, Idle = TimeSpan.FromMinutes(quiet)
    };
    var jobs = new Dictionary<int, string>(); var ports = new HashSet<int>(); var commands = new Dictionary<int, string>();
    List<EndSuggestion> Find(params ProcessSample[] list) => EndSuggestions.Find([P(4, "System", 0, user: ""), .. list], jobs, me, pid => commands.GetValueOrDefault(pid, ""), ports);
    void None(string why, params ProcessSample[] list) { var got = Find(list); Check(got.Count == 0, $"{why}: suggested {string.Join(", ", got.Select(s => s.Name))}"); }

    var build = Find(P(10, "MSBuild.exe", 900), P(11, "MSBuild.exe", 900), P(12, "conhost.exe", 10, @"C:\Windows\System32\conhost.exe", 5)).Single();
    Check(build.Safe && build.Name == ".NET build helper" && build.Processes.Count == 3 && build.Reserved == 205UL << 20, "copies of a build helper are one suggestion, with what they started");
    Same(39UL << 20, Find(P(13, "MSBuild.exe", mb: 13), P(14, "MSBuild.exe", mb: 13), P(15, "MSBuild.exe", mb: 13)).Single().Reserved, "many small helpers count together");
    commands[20] = "dotnet exec VBCSCompiler.dll"; Check(Find(P(20, "dotnet.exe")).Single().Safe, "a build server run by dotnet");
    commands[20] = "dotnet run my-server.dll"; Check(!Find(P(20, "dotnet.exe")).Single().Safe, "any other dotnet program is not known to be safe");
    foreach (var (line, rest) in new[] { ("\"C:\\a b\\x.exe\" run.py -v", "run.py -v"), ("x.exe run.py", "run.py"), ("x.exe", ""), ("\"C:\\a b\\x.exe\"", ""), ("", "") }) Same(rest, build with { Detail = line } is var b ? b.Arguments : "", "arguments of " + line);
    var chat = Find(P(30, "Discord.exe"), P(31, "Discord.exe", 30)).Single(); Check(!chat.Safe && chat.Processes[0].Pid == 30 && chat.Processes.Count == 2, "a chat app is the person's choice, main process first");
    Same(false, Find(P(40, "Unheard of.exe"), P(41, "conhost.exe", 40, @"C:\Windows\System32\conhost.exe", 5)).Single().Safe, "a program nobody knows is never recommended");

    None("quiet too short", P(10, "MSBuild.exe", quiet: 5)); None("small", P(10, "MSBuild.exe", mb: 5)); None("someone else's", P(10, "MSBuild.exe", user: "")); None("has a window", P(30, "Discord.exe", window: true));
    None("a part has a window", P(30, "steam.exe"), P(31, "game.exe", 30, window: true)); None("a part is busy", P(30, "steam.exe"), P(31, "game.exe", 30, quiet: 0));
    None("belongs to an open app", P(50, "Editor.exe", window: true), P(51, "cmd.exe", 50, @"C:\Windows\System32\cmd.exe"), P(52, "MSBuild.exe", 51));
    None("an AI app with the queue open", P(60, "agent.exe"), P(61, "rigq.exe", 60, mb: 5)); None("RigQueue", P(62, "RigQueue.exe")); None("part of Windows", P(63, "thing.exe", path: Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\thing.exe"));
    None("a waiting script", P(64, "bash.exe"), P(65, "python.exe", 64)); None("security", P(66, "ui.exe", path: @"C:\Program Files\Norton\ui.exe"));
    jobs[70] = "Render"; None("a running job", P(70, "MSBuild.exe")); ports.Add(71); None("a server", P(71, "node.exe"));
    Same(1, Find(P(80, "Editor.exe", window: true, created: 500), P(81, "MSBuild.exe", 80, created: 100)).Count, "a parent newer than its child only has a reused id");
});
Test("quiet and busy programs are told apart", () =>
{
    ProcessSampler.Activity Run(int seconds, Func<int, double> thread, double io = 0) { var a = new ProcessSampler.Activity(); for (var i = 0; i < seconds; i++) a.Add(1, thread(i), io, 0); return a; }
    Same(600.0, Run(600, _ => 0.1).Idle.TotalSeconds, "a sleeping program"); Same(TimeSpan.Zero, Run(600, _ => 5).Idle, "steady light work, such as playing music");
    Check(Run(600, i => i == 300 ? 60 : 0).Idle.TotalSeconds == 600, "one short blip"); Check(Run(600, i => i is > 300 and < 330 ? 100 : 0).Idle.TotalSeconds < 300, "real work starts the count again");
    Same(TimeSpan.Zero, Run(600, _ => 0, 1e6).Idle, "copying files"); var slept = new ProcessSampler.Activity(); slept.Add(28800, 0, 0, 0); Check(slept.Idle.TotalSeconds <= 5, "hours of sleep are not hours of quiet");
});
Test("suggestions on this PC leave open windows and this program alone", () =>
{
    Check(ProcessSampler.CommandLine(Environment.ProcessId).Contains("RigQueue.Tests", StringComparison.OrdinalIgnoreCase), "command line: " + ProcessSampler.CommandLine(Environment.ProcessId)); Same("", ProcessSampler.CommandLine(4), "a command line Windows keeps to itself");
    var sampler = new ProcessSampler(); sampler.Sample([]); var all = sampler.Sample([]);
    Same(0, EndSuggestions.Find(all, []).Count, "nothing is suggested before it was watched");
    var quiet = all.Select(p => p with { Idle = TimeSpan.FromHours(1) }).ToList(); // as if nothing here had moved for an hour
    var found = EndSuggestions.Find(quiet, []);
    foreach (var s in found) Console.WriteLine($"      {(s.Safe ? "safe " : "check")} {s.Name}, {s.Processes.Count} processes, {s.Reserved >> 20} MB");
    var ids = found.SelectMany(s => s.Processes).ToList(); Check(ids.All(p => !p.IsApp && p.Pid != Environment.ProcessId && p.User.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase)), "a program in use was suggested"); Same(ids.Count, ids.Distinct().Count(), "listed once");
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
