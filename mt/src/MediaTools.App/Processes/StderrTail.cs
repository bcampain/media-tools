using System.Text.RegularExpressions;
using MediaTools.Infrastructure.Logging;

namespace MediaTools.App.Processes;

/// <summary>
/// Watches a child process's stderr and remembers two things in case it fails:
/// the last few lines, for the step log, and the last line that reads like an error,
/// for the run manifest.
///
/// Implemented as a Queue capped at a fixed size (a ring buffer): enqueue the new line,
/// dequeue the oldest once full. The reason is tracked separately because HandBrake can
/// print dozens of routine lines after the one that matters, pushing it out of the buffer.
///
/// No lock is needed: Process raises ErrorDataReceived one event at a time per stream, and
/// callers only read this after the no-arg WaitForExit(), which guarantees every event
/// has been delivered.
/// </summary>
/// <param name="isNoise">Lines to ignore entirely, such as ffmpeg's progress updates.</param>
internal sealed partial class StderrTail(Func<string, bool>? isNoise = null)
{
    /// <summary>How many trailing lines to keep for the step log.</summary>
    internal const int MaxLines = 40;

    // Manifests are rewritten on every file, so one long line shouldn't bloat them.
    internal const int MaxReasonLength = 300;

    private readonly Queue<string> _lines = new(MaxLines);

    public IReadOnlyCollection<string> Lines => _lines;

    /// <summary>The last line that looked like an error, tidied up. Null if there wasn't one.</summary>
    public string? Reason { get; private set; }

    public void Add(string line)
    {
        if (isNoise?.Invoke(line) == true) return;
        if (_lines.Count == MaxLines) _lines.Dequeue();
        _lines.Enqueue(line);
        Reason = ParseReason(line) ?? Reason;
    }

    /// <summary>Writes the kept lines to the step log. <paramref name="step"/> is the log prefix.</summary>
    public void LogTo(ILogSink log, string step, string tool)
    {
        if (_lines.Count == 0) return;
        log.Error($"[{step}]   {tool} stderr (tail):");
        foreach (var line in _lines)
            log.Error($"[{step}]     {line}");
    }

    /// <summary>
    /// Returns the readable part of an error line, or null if the line isn't a useful error.
    /// Example: "[17:33:32] ERROR: avio_open2 failed" → "avio_open2 failed".
    /// </summary>
    internal static string? ParseReason(string line)
    {
        if (!LooksLikeError().IsMatch(line) || SaysNothingUseful().IsMatch(line)) return null;

        var text = Prefix().Replace(line, "").Trim();
        if (text.Length == 0) return null;
        return text.Length <= MaxReasonLength ? text : text[..MaxReasonLength] + "…";
    }

    // [GeneratedRegex] builds the matcher at compile time instead of at startup.
    [GeneratedRegex(@"\b(error|failed|failure|invalid|unable|cannot|could not|not found|no such|unrecognized|no space)\b|no title found",
        RegexOptions.IgnoreCase)]
    private static partial Regex LooksLikeError();

    // Closing summaries ("it failed") and routine counts ("0 decoder errors") hide the real cause.
    [GeneratedRegex(@"^\s*(encode failed \(error|conversion failed!)|\b0 (\w+ )?errors?\b", RegexOptions.IgnoreCase)]
    private static partial Regex SaysNothingUseful();

    // Leading "[17:33:32]" timestamps, "[matroska @ 0x7fe7]" component tags and "ERROR:".
    [GeneratedRegex(@"^\s*(\[[^\]]*\]\s*)*(error:\s*)?", RegexOptions.IgnoreCase)]
    private static partial Regex Prefix();
}
