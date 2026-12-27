using System.Diagnostics;

namespace MediaTools.App.Processes;

/// <summary>
/// Describes what a hung process is doing, for the log. This has to be taken before the process
/// is killed, because the evidence goes with it.
/// </summary>
internal static class ProcessSnapshot
{
    /// <summary>
    /// Returns a few readable lines: CPU time used, then its threads grouped by what they're
    /// waiting for. Best effort: whatever can't be read is left out, and it never throws.
    ///
    /// Reading the result:
    ///   - futex_*     waiting for another thread. If they all are, it's probably a deadlock.
    ///   - pipe_write  blocked printing output, so the problem is on mt's side.
    ///   - state D     stuck inside the kernel (disk or GPU driver). Can't be killed until it returns.
    ///
    /// It reads /proc, where Linux publishes process details as small text files, so the thread
    /// list is missing on macOS.
    /// </summary>
    public static IReadOnlyList<string> Describe(Process process)
    {
        var lines = new List<string>();
        try
        {
            lines.Add($"pid {process.Id}, CPU time used {process.TotalProcessorTime.TotalSeconds:F0}s");

            var taskDir = $"/proc/{process.Id}/task";
            if (!Directory.Exists(taskDir)) return lines;

            lines.AddRange(Directory.EnumerateDirectories(taskDir)
                .Select(ReadThread)
                .GroupBy(t => t)
                .OrderByDescending(g => g.Count())
                .Select(g => $"{g.Count()} thread(s) {g.Key}"));
        }
        catch (Exception ex)
        {
            // The process or one of its threads can exit while we're reading.
            lines.Add($"(snapshot incomplete: {ex.Message})");
        }
        return lines;
    }

    private static string ReadThread(string dir)
    {
        // The line looks like "State:\tS (sleeping)".
        var state = File.ReadLines(Path.Combine(dir, "status"))
            .FirstOrDefault(l => l.StartsWith("State:", StringComparison.Ordinal))?["State:".Length..].Trim();

        return $"in state {state ?? "unknown"}, waiting in {ReadWaitChannel(dir)}";
    }

    // The kernel function the thread is sleeping in. It says "0" when the thread is running or
    // when we aren't allowed to know.
    private static string ReadWaitChannel(string dir)
    {
        try
        {
            var name = File.ReadAllText(Path.Combine(dir, "wchan")).Trim();
            return name is "" or "0" ? "(unknown)" : name;
        }
        catch (Exception) { return "(unknown)"; }
    }
}
