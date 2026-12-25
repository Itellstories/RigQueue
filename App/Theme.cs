using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace RigQueue;

/// <summary>Colours for light and dark, following the Windows setting. Controls themselves use the Windows Fluent theme.</summary>
public static class Theme
{
    // One hue per resource everywhere in the app, so a colour always means the same thing.
    static readonly Dictionary<string, (string Light, string Dark)> Colors = new()
    {
        ["Plane"] = ("#F3F3F3", "#202020"), ["Panel"] = ("#FFFFFF", "#2B2B2B"), ["Chart"] = ("#FFFFFF", "#191919"),
        ["Line"] = ("#DEDEDE", "#3A3A3A"), ["Grid"] = ("#E7E7E7", "#303030"),
        ["Ink"] = ("#191919", "#EFEFEF"), ["InkDim"] = ("#5F5F5F", "#A3A3A3"),
        ["Hover"] = ("#0D000000", "#12FFFFFF"), ["Selected"] = ("#1A000000", "#22FFFFFF"),
        ["Cpu"] = ("#257DE0", "#338CED"), ["Gpu"] = ("#F47230", "#E76624"), ["Memory"] = ("#00B894", "#00A888"),
        ["MemoryDeep"] = ("#00705B", "#007766"), ["MemoryPale"] = ("#86DDCB", "#7FE0CD"),
        ["Disk"] = ("#F2A600", "#D28E05"), ["Network"] = ("#EE7FAC", "#E24D8B"), ["Second"] = ("#6A4CE2", "#9887EF"),
        ["Good"] = ("#0AAC23", "#0AAC23"), ["Warn"] = ("#C98A00", "#FBB315"), ["Bad"] = ("#DC3C3D", "#EB6263"), ["Quiet"] = ("#8A8A8A", "#8A8A8A"),
        ["Block"] = ("#CCE3FD", "#0F4A96"), ["BlockFill"] = ("#9DC8F7", "#1757AC"), ["BlockIdle"] = ("#E6E6E6", "#383838"),
    };

    public static bool Dark { get; private set; }
    public static event Action? Changed;

    static bool? _forced;

    /// <param name="mode">"light" or "dark" to override Windows; anything else follows it.</param>
    public static void Start(string? mode)
    {
        _forced = mode switch { "light" => false, "dark" => true, _ => null };
        if (_forced is { } dark) Application.Current.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
        Apply();
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category == UserPreferenceCategory.General) Application.Current?.Dispatcher.BeginInvoke(() => { if (ReadDark() != Dark) Apply(); });
        };
    }

    static bool ReadDark()
    {
        if (_forced is { } dark) return dark;
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is 0;
    }

    static void Apply()
    {
        Dark = ReadDark();
        foreach (var (name, (light, dark)) in Colors)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Dark ? dark : light));
            brush.Freeze();
            Application.Current.Resources[name] = brush;
        }
        Changed?.Invoke();
    }

    public static SolidColorBrush Brush(string name) => (SolidColorBrush)Application.Current.Resources[name];
    public static Color Color(string name) => Brush(name).Color;
}
