using System.Text;
using System.Text.RegularExpressions;

namespace RigQueue.Core.Queue;

public static partial class LogText
{
    const int MaxTail = 64 * 1024;

    /// <summary>Drops colour codes and turns progress-bar rewrites into separate lines.</summary>
    public static string Clean(string text) => LoneReturn().Replace(Ansi().Replace(text, ""), "\n");
    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[@-Z\\-_])")] private static partial Regex Ansi();
    [GeneratedRegex(@"\r+(?!\n)")] private static partial Regex LoneReturn();

    /// <summary>The last lines of a log that may still be growing, and whether anything before them was left out.</summary>
    public static (string Text, bool Cut) Tail(string path, int lines)
    {
        if (lines == 0) return ("", false);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var cut = file.Length > MaxTail;
            if (cut) file.Position = file.Length - MaxTail;
            var bytes = new byte[(int)Math.Min(file.Length, MaxTail)];
            var text = Encoding.UTF8.GetString(bytes, 0, file.ReadAtLeast(bytes, bytes.Length, false));
            if (cut) text = text[(text.IndexOf('\n') + 1)..];
            var all = Clean(text).ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
            return (string.Join('\n', all.TakeLast(lines)), cut || all.Length > lines);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ("", false); } // nothing printed yet
    }
}
