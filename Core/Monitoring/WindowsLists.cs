using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace RigQueue.Core.Monitoring;

// ---------------------------------------------------------------- services

public sealed record ServiceItem(string Name, string DisplayName, string Status, int Pid, string StartType);

public static class WindowsServices
{
    public static unsafe List<ServiceItem> List()
    {
        var manager = OpenSCManagerW(null, null, 5); // connect + enumerate
        if (manager == 0) throw new Win32Exception();
        try
        {
            uint resume = 0;
            EnumServicesStatusExW(manager, 0, 0x30, 3, null, 0, out var needed, out _, ref resume, null);
            var buffer = new byte[needed + 4096];
            var list = new List<ServiceItem>();
            fixed (byte* p = buffer)
            {
                resume = 0;
                if (!EnumServicesStatusExW(manager, 0, 0x30, 3, p, (uint)buffer.Length, out _, out var count, ref resume, null)) throw new Win32Exception();
                for (var i = 0; i < count; i++)
                {
                    var item = p + i * 56; // ENUM_SERVICE_STATUS_PROCESSW on x64
                    var name = new string(*(char**)item);
                    var state = *(uint*)(item + 20) switch
                    {
                        1 => "Stopped", 2 => "Starting", 3 => "Stopping", 4 => "Running", 5 => "Resuming", 6 => "Pausing", 7 => "Paused", _ => "Unknown"
                    };
                    list.Add(new ServiceItem(name, new string(*(char**)(item + 8)), state, *(int*)(item + 44), ReadStartType(name)));
                }
            }
            return list.OrderBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        finally { CloseServiceHandle(manager); }
    }

    static string ReadStartType(string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            return key?.GetValue("Start") switch
            {
                2 => key.GetValue("DelayedAutostart") is 1 ? "Automatic (delayed)" : "Automatic",
                3 => "Manual", 4 => "Disabled", _ => ""
            };
        }
        catch (System.Security.SecurityException) { return ""; }
    }

    public static void Start(string name) => With(name, 0x10, s => StartServiceW(s, 0, 0));
    public static void Stop(string name) => With(name, 0x20, s => ControlService(s, 1, out _));

    static void With(string name, uint access, Func<IntPtr, bool> action)
    {
        var manager = OpenSCManagerW(null, null, 1);
        if (manager == 0) throw new Win32Exception();
        try
        {
            var service = OpenServiceW(manager, name, access);
            if (service == 0) throw new Win32Exception();
            try { if (!action(service)) throw new Win32Exception(); }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus { public uint Type, State, Accepted, ExitCode, SpecificCode, CheckPoint, WaitHint; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll")] static extern bool CloseServiceHandle(IntPtr handle);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool StartServiceW(IntPtr service, uint argc, nint argv);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern unsafe bool EnumServicesStatusExW(IntPtr manager, int level, uint type, uint state, byte* buffer, uint size, out uint needed, out uint count, ref uint resume, string? group);
}

// ---------------------------------------------------------------- startup apps

public sealed record StartupItem(string Name, string Command, string Source, bool Enabled, bool AllUsers, string ApprovedKey, string ApprovedValue);

public static class StartupApps
{
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Run32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    public static List<StartupItem> List()
    {
        var items = new List<StartupItem>();
        FromRegistry(items, false, Run, "Run");
        FromRegistry(items, true, Run, "Run");
        FromRegistry(items, true, Run32, "Run32");
        FromFolder(items, false, Environment.SpecialFolder.Startup);
        FromFolder(items, true, Environment.SpecialFolder.CommonStartup);
        return items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    static RegistryKey Hive(bool allUsers) => allUsers ? Registry.LocalMachine : Registry.CurrentUser;

    static void FromRegistry(List<StartupItem> items, bool allUsers, string path, string approved)
    {
        using var key = Hive(allUsers).OpenSubKey(path);
        if (key is null) return;
        foreach (var name in key.GetValueNames().Where(n => n.Length > 0))
            items.Add(new StartupItem(name, key.GetValue(name)?.ToString() ?? "", allUsers ? "Registry, all users" : "Registry, you",
                IsEnabled(allUsers, Approved + approved, name), allUsers, Approved + approved, name));
    }

    static void FromFolder(List<StartupItem> items, bool allUsers, Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder);
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path))
        {
            var name = Path.GetFileName(file);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(new StartupItem(Path.GetFileNameWithoutExtension(file), file, allUsers ? "Startup folder, all users" : "Startup folder, you",
                IsEnabled(allUsers, Approved + "StartupFolder", name), allUsers, Approved + "StartupFolder", name));
        }
    }

    static bool IsEnabled(bool allUsers, string path, string name)
    {
        using var key = Hive(allUsers).OpenSubKey(path);
        return key?.GetValue(name) is not byte[] { Length: > 0 } data || (data[0] & 1) == 0; // odd first byte = turned off
    }

    /// <summary>Flips the same switch Task Manager and Settings use, so all three agree. The entry itself is never deleted.</summary>
    public static void SetEnabled(StartupItem item, bool enabled)
    {
        using var key = Hive(item.AllUsers).CreateSubKey(item.ApprovedKey, true);
        var data = new byte[12];
        data[0] = (byte)(enabled ? 2 : 3);
        if (!enabled) BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(data, 4);
        key.SetValue(item.ApprovedValue, data, RegistryValueKind.Binary);
    }
}

// ---------------------------------------------------------------- signed-in users

public sealed record UserSession(int Id, string User, string State);

public static class UserSessions
{
    public static unsafe List<UserSession> List()
    {
        var list = new List<UserSession>();
        if (!WTSEnumerateSessionsW(0, 0, 1, out var data, out var count)) return list;
        for (var i = 0; i < count; i++)
        {
            var item = (byte*)data + i * 24; // WTS_SESSION_INFOW on x64
            var id = *(int*)item;
            var state = *(int*)(item + 16) switch { 0 => "Active", 1 => "Connected", 4 => "Disconnected", _ => "Other" };
            if (!WTSQuerySessionInformationW(0, id, 5, out var text, out _)) continue; // 5 = user name
            var user = Marshal.PtrToStringUni(text) ?? "";
            WTSFreeMemory(text);
            if (user.Length > 0) list.Add(new UserSession(id, user, state));
        }
        WTSFreeMemory(data);
        return list;
    }

    [DllImport("wtsapi32.dll")] static extern bool WTSEnumerateSessionsW(nint server, int reserved, int version, out nint data, out int count);
    [DllImport("wtsapi32.dll")] static extern bool WTSQuerySessionInformationW(nint server, int session, int infoClass, out nint data, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(nint memory);
}

// ---------------------------------------------------------------- hardware plugged into this PC

public sealed record AttachedDevice(string Id, string Name, string Type, string? Port);

public static class AttachedDevices
{
    static readonly Guid BluetoothConnected = new("83DA6326-97A6-4088-9453-A1923F573B29");

    /// <summary>USB devices, serial ports and Bluetooth devices that are connected right now.</summary>
    public static List<AttachedDevice> List()
    {
        var found = new List<(AttachedDevice Device, int Rank, string Group)>();
        var set = SetupDiGetClassDevsW(0, null, 0, 6); // present + all classes
        if (set == -1) return [];
        try
        {
            var info = new DevInfo { Size = (uint)Marshal.SizeOf<DevInfo>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(set, i, ref info); i++)
            {
                var id = InstanceId(set, ref info);
                var cls = Text(set, ref info, 7);
                var name = Text(set, ref info, 12); // friendly name
                if (name.Length == 0) name = Text(set, ref info, 0);
                if (name.Length == 0) continue;
                var port = System.Text.RegularExpressions.Regex.Match(name, @"\((COM\d+)\)") is { Success: true } m ? m.Groups[1].Value : null;
                var upper = id.ToUpperInvariant();

                if (upper.StartsWith(@"BTHENUM\DEV_") || upper.StartsWith(@"BTHLE\DEV_"))
                {
                    // Windows lists every paired device as present; ask whether it is actually connected.
                    if (IsConnected(set, ref info)) found.Add((new(id, name, "Bluetooth", null), 0, id));
                    continue;
                }
                var ports = cls.Equals("Ports", StringComparison.OrdinalIgnoreCase);
                if (ports && upper.StartsWith("BTHENUM")) continue; // Bluetooth serial stubs exist even with nothing connected
                if (!ports && !upper.StartsWith(@"USB\") && !upper.StartsWith(@"USBSTOR\") && !upper.StartsWith(@"SCSI\DISK")) continue;
                if (cls.Length == 0 || upper.Contains("ROOT_HUB") || name.Contains("Hub", StringComparison.OrdinalIgnoreCase)) continue;
                if (upper.StartsWith(@"SCSI\DISK") && !name.Contains("USB", StringComparison.OrdinalIgnoreCase)) continue; // internal drive

                var type = cls.ToUpperInvariant() switch
                {
                    "PORTS" => "Serial port", "WPD" => "Phone or media device", "DISKDRIVE" or "SCSIADAPTER" => "Storage", "HIDCLASS" or "KEYBOARD" or "MOUSE" => "Input device",
                    "CAMERA" or "IMAGE" => "Camera", "MEDIA" or "AUDIOENDPOINT" => "Audio", "PRINTER" => "Printer", "NET" => "Network adapter",
                    "BLUETOOTH" => "Bluetooth adapter", "ANDROIDUSBDEVICECLASS" => "Android debugging", _ => "USB device"
                };
                // One gadget shows up as several interfaces; keep the most descriptive one for each vendor + product.
                var group = System.Text.RegularExpressions.Regex.Match(upper, @"VID_[0-9A-F]{4}&PID_[0-9A-F]{4}") is { Success: true } vp && !ports ? vp.Value : id;
                var generic = name is "USB Input Device" or "USB Composite Device" or "USB Mass Storage Device" || name.Contains("Composite");
                var rank = type == "Phone or media device" ? 0 : generic ? 3 : type is "Android debugging" or "USB device" ? 2 : 1;
                found.Add((new(id, name, type, port), rank, group));
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return found.GroupBy(f => f.Group).Select(g => g.OrderBy(f => f.Rank).ThenBy(f => f.Device.Id, StringComparer.Ordinal).First().Device)
            .OrderBy(d => d.Type).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    static unsafe string InstanceId(nint set, ref DevInfo info)
    {
        var buffer = stackalloc char[512];
        return SetupDiGetDeviceInstanceIdW(set, ref info, buffer, 512, out _) ? new string(buffer) : "";
    }

    static unsafe string Text(nint set, ref DevInfo info, uint property)
    {
        var buffer = stackalloc char[512];
        return SetupDiGetDeviceRegistryPropertyW(set, ref info, property, out _, (byte*)buffer, 1022, out _) ? new string(buffer).Trim() : "";
    }

    static unsafe bool IsConnected(nint set, ref DevInfo info)
    {
        var key = new PropertyKey { Id = BluetoothConnected, Pid = 15 };
        byte value = 0;
        return SetupDiGetDevicePropertyW(set, ref info, ref key, out var type, &value, 1, out _, 0) && type == 0x11 && value != 0;
    }

    [StructLayout(LayoutKind.Sequential)] struct DevInfo { public uint Size; public Guid Class; public uint Inst; public nint Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Id; public uint Pid; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern nint SetupDiGetClassDevsW(nint cls, string? enumerator, nint parent, uint flags);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInfo(nint set, uint index, ref DevInfo info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(nint set);
    [DllImport("setupapi.dll")] static extern unsafe bool SetupDiGetDeviceInstanceIdW(nint set, ref DevInfo info, char* id, uint size, out uint needed);
    [DllImport("setupapi.dll")] static extern unsafe bool SetupDiGetDeviceRegistryPropertyW(nint set, ref DevInfo info, uint property, out uint type, byte* buffer, uint size, out uint needed);
    [DllImport("setupapi.dll")] static extern unsafe bool SetupDiGetDevicePropertyW(nint set, ref DevInfo info, ref PropertyKey key, out uint type, byte* buffer, uint size, out uint needed, uint flags);
}
