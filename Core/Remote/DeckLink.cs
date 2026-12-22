using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TaskDeck.Core.Remote;

/// <summary>A problem worth showing to whoever made the request, in words they can act on.</summary>
public sealed class DeckException(string message) : Exception(message);

/// <summary>
/// Talks to the running app over a named pipe. Each connection carries one request and one answer, both a single line of JSON.
/// </summary>
public static class DeckLink
{
    public const int MaxLine = 1024 * 1024;

    public static string DefaultDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaskDeck");

    /// <summary>Names the pipe and the single-copy lock, so that each data folder has its own.</summary>
    public static string Key(string dataDir) => "TaskDeck-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDir).ToUpperInvariant())))[..16];

    /// <param name="from">The name of the program asking.</param>
    public static async Task<JsonObject> Send(string dataDir, string from, string op, JsonObject? args = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // CurrentUserOnly also makes sure that the other end is not somebody else's program using the same name.
        await using var pipe = new NamedPipeClientStream(".", Key(dataDir), PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(2000, timeout.Token);
            var request = new JsonObject { ["op"] = op, ["from"] = from, ["args"] = args?.DeepClone() ?? new JsonObject() };
            await WriteLine(pipe, request, timeout.Token);
            var answer = JsonNode.Parse(await ReadLine(pipe, timeout.Token) ?? throw new IOException()) as JsonObject ?? throw new IOException();
            if (answer["error"] is { } error) throw new DeckException(error.GetValue<string>());
            return answer["result"] as JsonObject ?? throw new IOException();
        }
        catch (TimeoutException) { throw new DeckException("Task Deck isn't open. Open it on this PC and try again."); }
        catch (UnauthorizedAccessException) { throw new DeckException("Task Deck refused the connection. If only one of the two runs as administrator, run both the same way."); }
        catch (OperationCanceledException) { throw new DeckException("Task Deck didn't answer in time. It may still have received the request, so check the queue before trying again."); }
        catch (Exception e) when (e is IOException or JsonException) { throw new DeckException("The connection to Task Deck broke off. It may have received the request, so check the queue before trying again."); }
    }

    internal static async Task WriteLine(Stream stream, JsonNode node, CancellationToken stop)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(Text(node) + "\n"), stop);
        await stream.FlushAsync(stop);
    }

    internal static async Task<string?> ReadLine(Stream stream, CancellationToken stop)
    {
        using var line = new MemoryStream();
        var chunk = new byte[4096];
        while (await stream.ReadAsync(chunk, stop) is > 0 and var got)
        {
            var end = Array.IndexOf(chunk, (byte)'\n', 0, got);
            line.Write(chunk, 0, end < 0 ? got : end);
            if (line.Length > MaxLine) throw new IOException("The message is too long.");
            if (end >= 0) return Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
        }
        return null;
    }

    /// <summary>Written by hand rather than through JsonSerializer, which the trimmed command-line build can't use.</summary>
    public static string Text(JsonNode node, bool indented = false)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) node.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
