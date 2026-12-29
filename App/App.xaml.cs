using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using RigQueue.Core.Monitoring;
using RigQueue.Core.Queue;
using RigQueue.Core.Remote;

namespace RigQueue;

public partial class App : Application
{
    public static MonitorService Monitor { get; private set; } = null!;
    public static QueueEngine Queue { get; private set; } = null!;
    public static MessageBoard Board { get; private set; } = null!;
    public static DeviceWatcher Watcher { get; private set; } = null!;
    public static Tools Tools { get; } = new();
    public static string DataDir { get; private set; } = "";
    public static bool IsAdmin { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    Mutex? _single;
    EventWaitHandle? _show;
    RigServer? _server;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? Option(string name) => Array.IndexOf(e.Args, name) is >= 0 and var i && i + 1 < e.Args.Length ? e.Args[i + 1] : null;
        DataDir = Path.GetFullPath(Option("--data") ?? RigLink.DefaultDataDir);

        // Two copies sharing one queue would run every job twice.
        var key = RigLink.Key(DataDir);
        _single = new Mutex(false, key);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-show");
        bool first;
        try { first = _single.WaitOne(e.Args.Contains("--restarted") ? 15000 : 0); }
        catch (AbandonedMutexException) { first = true; }
        if (!first) { _show.Set(); Shutdown(); return; }

        if (Option("--data") is null && Old() is { } problem)
        {
            MessageBox.Show(problem, "RigQueue", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, x) =>
        {
            x.Handled = true;
            try { File.AppendAllText(Path.Combine(DataDir, "errors.log"), $"{DateTime.Now:s} {x.Exception}\n\n"); } catch (IOException) { }
            Tell("Something went wrong: " + x.Exception.Message);
        };

        Theme.Start(Option("--theme"));
        Monitor = new MonitorService();
        Queue = new QueueEngine(DataDir, Tools, d => Watcher?.Status(d) ?? new DeviceStatus(d.Kind == DeviceKind.ThisPc, ""), LoadOf);
        Board = new MessageBoard(DataDir, Queue, rule => WakeCommand.Build(rule, Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "rigq.exe"), DataDir));
        Watcher = new DeviceWatcher(Tools, Queue.Devices, Queue.SaveDevice, (id, os) => Queue.EditDevice(id, d => d.Os = os));

        var window = new MainWindow(Option("--page"));
        MainWindow = window;
        window.Show();
        SessionEnding += (_, _) => window.Leaving(); // signing out must not be held up by a window that wants to stay
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.BeginInvoke(window.BringForward), null, -1, false);
        _server = new RigServer(DataDir, Queue, Board, Watcher.Status, LoadOf);
        if (Queue.StartupWarning is { } warning) Tell(warning);
    }

    /// <summary>Takes over the queue from when the app was called Task Deck; what is in the way, or null when all is fine.</summary>
    static string? Old()
    {
        try
        {
            return RigLink.TakeOver(RigLink.OldDataDir, RigLink.DefaultDataDir) ? null
                : "Task Deck, the old version of RigQueue, is still open. Right-click its icon by the clock and choose Quit Task Deck, then open RigQueue again. Your queue moves over by itself.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Your Task Deck queue couldn't be moved to RigQueue: {e.Message}\n\nIt is still in {RigLink.OldDataDir}. Close programs that use that folder, then open RigQueue again.";
        }
    }

    /// <summary>What start conditions compare with: ten seconds of this PC, or the latest reading from another device.</summary>
    static Load? LoadOf(Device device)
    {
        const double gb = 1 << 30;
        if (device.Kind is DeviceKind.Ssh or DeviceKind.Android)
        {
            var s = Watcher.Status(device);
            return s.Online ? new Load(s.Cpu, null, s.MemTotal == 0 ? null : s.MemAvailable / gb) : null;
        }
        var recent = Monitor.History(TimeSpan.FromSeconds(10));
        if (recent.Count < 5) return null;
        return new Load(recent.Average(s => s.Cpu), recent[^1].Gpus.Count == 0 ? null : recent.Average(s => s.GpuPeak), recent[^1].MemAvailable / gb);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _server?.Dispose();
        Queue?.Dispose();
        Watcher?.Dispose();
        Monitor?.Dispose();
        base.OnExit(e);
    }

    // ---- shared helpers for pages ----

    public static void Tell(string text) => MessageBox.Show(Current.MainWindow!, text, "RigQueue", MessageBoxButton.OK, MessageBoxImage.Information);
    public static bool Ask(string text) => MessageBox.Show(Current.MainWindow!, text, "RigQueue", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    /// <summary>Runs something that may need administrator rights and explains the problem when it does.</summary>
    public static bool Try(string what, Action action)
    {
        try { action(); return true; }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or Win32Exception { NativeErrorCode: 5 })
        {
            if (IsAdmin) Tell($"Windows doesn't allow this, even for an administrator: {what}.");
            else if (Ask($"This needs administrator rights: {what}.\n\nRestart RigQueue as administrator?{(Queue.RunningCount > 0 ? " Running jobs will be stopped." : "")}")) RestartAsAdmin();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException) { Tell($"Couldn't {what}. {e.Message}"); }
        return false;
    }

    static void RestartAsAdmin()
    {
        try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--restarted --data {Launching.Arg(DataDir)}") { UseShellExecute = true, Verb = "runas" }); }
        catch (Win32Exception) { return; } // the person said no to the Windows prompt
        ((MainWindow)Current.MainWindow!).CloseNow();
    }

    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    /// <summary>Stops the PC from going to sleep in the middle of a job. The screen may still turn off.</summary>
    public static void KeepAwake(bool on) => SetThreadExecutionState(on ? 0x80000001u : 0x80000000u);
}
