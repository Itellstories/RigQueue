using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace RigQueue.Core.Remote;

/// <summary>
/// A published program keeps its parts in its own file and reads each one when it is first needed. An AI app can keep
/// rigq.exe running for days, and an update replaces that file in the meantime. So read everything at the start.
/// </summary>
public static class Preload
{
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Parts that were trimmed away aren't needed, and are skipped.")]
    public static int Everything(Assembly first)
    {
        var seen = new HashSet<string>();
        var next = new Queue<Assembly>([first]);
        var loaded = 0;
        while (next.TryDequeue(out var assembly))
            foreach (var name in assembly.GetReferencedAssemblies())
            {
                if (!seen.Add(name.Name ?? "")) continue;
                try { next.Enqueue(Assembly.Load(name)); loaded++; }
                catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException) { }
            }
        return loaded;
    }
}
