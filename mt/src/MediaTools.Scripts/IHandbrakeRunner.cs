using MediaTools.Domain.Models;
using MediaTools.Infrastructure.Logging;

namespace MediaTools.Scripts;

/// <summary>
/// Contract for the handbrake encoding step.
///
/// The handbrake runner is a native C# implementation that processes multiple
/// files and reports per-file progress so the mt-dashboard can display a
/// progress bar while encoding is running.
///
/// The <paramref name="onProgress"/> callback is optional:
/// - PipelineCommandHandler provides a callback that writes file progress to the manifest.
/// - HandbrakeCommandHandler (standalone `mt handbrake` invocations) passes null
///   because no pipeline manifest exists in that context.
/// </summary>
public interface IHandbrakeRunner
{
    /// <summary>
    /// Means "stalled". It's recorded for each file that stalled, and RunAsync returns it when
    /// the step gave up early because several stalled in a row.
    ///
    /// It's 124 because that's what the Linux `timeout` command returns, and HandBrakeCLI doesn't
    /// use it. It's on the interface because it's part of the contract: the pipeline handler
    /// has to recognize it without knowing which runner it's talking to.
    /// </summary>
    const int StalledExitCode = 124;

    Task<int> RunAsync(
        string                     target,
        PipelineRun                run,
        HandbrakeScriptOptions     options,
        Action<StepFileProgress>?  onProgress,
        ILogSink                   log,
        CancellationToken          ct,
        IReadOnlySet<string>?      inheritedFiles = null);
}
