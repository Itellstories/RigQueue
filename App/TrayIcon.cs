using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TaskDeck;

/// <summary>The icon by the clock, and the Windows notifications that come from it.</summary>
public sealed unsafe class TrayIcon : IDisposable
{
    const uint Message = 0x8000 + 41, WithTip = 0x87; // message, icon, tooltip, and show the tooltip

    readonly IntPtr _window, _icon;
    readonly HwndSource _source;
    readonly uint _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    string _tip = "Task Deck";

    public event Action? Opened, MenuWanted, NoticeClicked;

    public TrayIcon(Window window)
    {
        _window = new WindowInteropHelper(window).EnsureHandle();
        _source = HwndSource.FromHwnd(_window)!;
        _source.AddHook(Hook);
        IntPtr small;
        ExtractIconExW(Environment.ProcessPath!, 0, null, &small, 1);
        _icon = small;
        Add();
    }

    void Add()
    {
        var data = Data(WithTip);
        Shell_NotifyIconW(0, &data);
        data.Version = 4;
        Shell_NotifyIconW(4, &data);
    }

    NotifyData Data(uint flags)
    {
        var data = new NotifyData { Size = sizeof(NotifyData), Window = _window, Id = 1, Flags = flags, Callback = Message, Icon = _icon };
        Copy(_tip, data.Tip, 128);
        return data;
    }

    static void Copy(string text, char* to, int size)
    {
        if (text.Length >= size) text = text[..(size - 2)] + "…";
        text.AsSpan().CopyTo(new Span<char>(to, size - 1));
    }

    public void SetTip(string tip)
    {
        if (tip == _tip) return;
        _tip = tip;
        var data = Data(WithTip);
        Shell_NotifyIconW(1, &data);
    }

    public void Notify(string title, string text, bool warning)
    {
        var data = Data(WithTip | 0x10);
        Copy(title, data.InfoTitle, 64);
        Copy(text.Length > 0 ? text : " ", data.Info, 256);
        data.InfoFlags = (warning ? 2u : 1u) | 0x80; // stays quiet during Do not disturb
        Shell_NotifyIconW(1, &data);
    }

    IntPtr Hook(IntPtr window, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        if (message == _taskbarCreated) Add(); // Explorer restarted and forgot every icon
        else if (message == Message)
        {
            handled = true;
            switch ((int)l & 0xFFFF)
            {
                case 0x400 or 0x401: Opened?.Invoke(); break;
                case 0x7B: MenuWanted?.Invoke(); break;
                case 0x405: NoticeClicked?.Invoke(); break;
            }
        }
        return 0;
    }

    public void Dispose()
    {
        var data = Data(0);
        Shell_NotifyIconW(2, &data);
        _source.RemoveHook(Hook);
        if (_icon != 0) DestroyIcon(_icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NotifyData
    {
        public int Size; public IntPtr Window; public uint Id, Flags, Callback; public IntPtr Icon;
        public fixed char Tip[128]; public uint State, StateMask; public fixed char Info[256]; public uint Version;
        public fixed char InfoTitle[64]; public uint InfoFlags; public Guid Item; public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll")] static extern int Shell_NotifyIconW(uint action, NotifyData* data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint ExtractIconExW(string file, int index, IntPtr* large, IntPtr* small, uint count);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessageW(string name);
}
