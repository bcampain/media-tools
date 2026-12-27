using System.Diagnostics;

namespace MediaTools.App.Processes;

/// <summary>
/// Notices when a child process has stopped making progress, so the caller can kill it.
///
/// This is a "watchdog timer": a countdown that every sign of life restarts. If it ever
/// reaches zero, the process is presumed hung.
///
/// It builds on a linked CancellationTokenSource. <see cref="Token"/> is cancelled when either
/// the user presses Ctrl+C (the outer token) or the countdown runs out (CancelAfter). Both
/// reach the caller as the same OperationCanceledException, so <see cref="HasStalled"/> says
/// which one it was.
///
/// Only output that differs from the previous line counts. HandBrake reprints its progress line
/// several times a second whether or not the percentage moves, so "it's still printing" doesn't
/// prove "it's still encoding".
/// </summary>
internal sealed class StallWatchdog : IDisposable
{
    private readonly TimeSpan                _limit;
    private readonly CancellationToken       _userToken;
    private readonly CancellationTokenSource _cts;
    private readonly Stopwatch               _sinceProgress = Stopwatch.StartNew();

    // stdout and stderr events arrive on different threads, so shared state needs a lock.
    private readonly Lock _gate = new();
    private string? _lastLine;
    private bool    _disposed;

    public StallWatchdog(TimeSpan limit, CancellationToken userToken)
    {
        _limit     = limit;
        _userToken = userToken;
        _cts       = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        Token      = _cts.Token;
        _cts.CancelAfter(limit);
    }

    /// <summary>Cancelled on a stall or by the user. Wait on the process with this.</summary>
    public CancellationToken Token { get; }

    /// <summary>True if the countdown ran out. A Ctrl+C always wins, so it's never taken for a stall.</summary>
    public bool HasStalled => Token.IsCancellationRequested && !_userToken.IsCancellationRequested;

    /// <summary>The last thing the process printed. Null if it never printed anything.</summary>
    public string? LastLine { get { lock (_gate) return _lastLine; } }

    /// <summary>How long it has been since the output last changed.</summary>
    public TimeSpan SinceProgress { get { lock (_gate) return _sinceProgress.Elapsed; } }

    /// <summary>Call for every line of output. A new one restarts the countdown.</summary>
    public void Record(string line)
    {
        var text = line.Trim();
        if (text.Length == 0) return;

        lock (_gate)
        {
            if (_disposed || text == _lastLine) return;
            _lastLine = text;
            _sinceProgress.Restart();
            _cts.CancelAfter(_limit);   // replaces the previous countdown
        }
    }

    public void Dispose()
    {
        // A late output event can still arrive after this, which is why Record checks _disposed.
        lock (_gate)
        {
            _disposed = true;
            _cts.Dispose();
        }
    }
}
