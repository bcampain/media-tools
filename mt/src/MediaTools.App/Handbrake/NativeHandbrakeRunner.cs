using System.Diagnostics;
using MediaTools.App.FileSystem;
using MediaTools.App.Processes;
using MediaTools.Domain.FileMapping;
using MediaTools.Domain.Models;
using MediaTools.Infrastructure.Logging;
using MediaTools.Infrastructure.Notifications;
using MediaTools.Scripts;

namespace MediaTools.App.Handbrake;

/// <summary>
/// Native C# implementation of the handbrake encoding step.
/// Replaces the old HandbrakeRunner that shelled out to /usr/local/bin/handbrake_mp4.
///
/// Responsibilities:
///   1. Discover video files under the target path up to maxDepth.
///   2. Map each input file to its expected staging output path via VideoPathMapper.
///   3. Run HandBrakeCLI for each file, streaming progress to the log sink.
///   4. Report per-file progress via the onProgress callback so the pipeline handler
///      can update the manifest and the mt-dashboard can render a live progress bar.
///
/// HandBrakeCLI encoding options:
///   - Container:       MP4 (av_mp4)
///   - Video encoder:   x265 (HEVC) — best size/quality tradeoff for archival
///   - Quality (CRF):   from options.Quality (default 23 in PipelineCommandHandler)
///   - Encoder preset:  from options.Preset  (default "fast")
///   - Audio:           copy AAC/AC3/EAC3/DTS tracks; fallback-encode others to AAC
///   - Subtitles:       all embedded tracks, plus an external Subs/&lt;stem&gt;[.en].srt if present
///                      (soft, English, not default). See BuildHandBrakeArgs.
///
/// Temporary output:
///   HandBrakeCLI writes to a "_tmp_" file (see TempFileName), which is renamed to the real
///   name only after a successful encode. A stopped run therefore can't leave a partial file that a
///   resumed run would mistake for a finished one. NativeNormalizeRunner does the same.
///
/// Stalled encodes:
///   HandBrakeCLI can hang without exiting. If it makes no progress for StallLimit, it's killed,
///   the file is marked Failed with exit code StalledExitCode, and the batch moves on.
///   After MaxStallsInARow the step gives up, because then the files aren't the problem.
///   See StallWatchdog.
///
/// Progress is reported after each file completes (or fails), and once at the start
/// with all files as "pending" so the dashboard can show the total file count immediately.
/// </summary>
public class NativeHandbrakeRunner(
    VideoFileScanner scanner, 
    IDiscordNotifier discord) : IHandbrakeRunner
{
    // Ordered list of paths to check for HandBrakeCLI at startup.
    private static readonly string[] CandidatePaths =
    [
        "/usr/local/bin/HandBrakeCLI",
        "/usr/bin/HandBrakeCLI",
        "/opt/homebrew/bin/HandBrakeCLI",
        "/Applications/HandBrakeCLI",   // macOS drag-and-drop install
    ];

    // Giving up after repeated failures is a simple "circuit breaker". One stall is bad luck, but
    // three in a row points to the GPU or its driver, and every file after that would fail too.
    internal const int MaxStallsInARow = 3;

    // A healthy encode reports progress several times a second. The longest normal silence is the
    // scan before it or writing out the finished mp4 after it, so 5 minutes leaves plenty of room.
    // `init` lets tests shorten it with an object initializer; DI uses the default.
    internal TimeSpan StallLimit { get; init; } = TimeSpan.FromMinutes(5);

    // Lets tests run a stand-in script instead of the real HandBrakeCLI.
    internal string? HandBrakePathOverride { get; init; }

    // How long to wait for a killed process to go away.
    private static readonly TimeSpan KillGracePeriod = TimeSpan.FromSeconds(10);

    // Lazy so the PATH search happens once, on first use, for the lifetime of the
    // singleton. The executable path never changes while the process is running.
    private readonly Lazy<string?> _handBrakePath = new(FindHandBrakeCLI);

    // ─────────────────────────────────────────────────────────────────────────

    public async Task<int> RunAsync(
        string                    target,
        PipelineRun               run,
        HandbrakeScriptOptions    options,
        Action<StepFileProgress>? onProgress,
        ILogSink                  log,
        CancellationToken         ct,
        IReadOnlySet<string>?     inheritedFiles = null)
    {
        var hbPath = HandBrakePathOverride ?? _handBrakePath.Value;
        if (hbPath is null)
        {
            log.Error("[handbrake] HandBrakeCLI not found.");
            log.Error("[handbrake] Checked: " + string.Join(", ", CandidatePaths));
            log.Error("[handbrake] Install HandBrakeCLI and ensure it is on PATH.");
            return 1;
        }

        log.Info($"[handbrake] Using HandBrakeCLI: {hbPath}");
        log.Info($"[handbrake] Stall limit: {FormatDuration(StallLimit)} without progress");

        // ── Discover input files ──────────────────────────────────────────────
        var inputFiles = File.Exists(target)
            ? scanner.ScanSingleFile(target)
            : scanner.Scan(target, options.MaxDepth);

        if (inputFiles.Count == 0)
        {
            log.Warn($"[handbrake] No video files found under: {target}");
            log.Warn("[handbrake] Nothing to do. Exiting with success.");
            await discord.NotifyAsync(
                "⚠️ Step 1 of 3: HandBrake finished",
                $"Target: {target} | run_id={run.RunId}\nNo source video files found, nothing to do.",
                run.LogFile, ct);
            return 0;
        }

        log.Info($"[handbrake] Found {inputFiles.Count} file(s) to encode.");

        // ── Strip commas from incoming filenames ──────────────────────────────
        inputFiles = SanitizeIncomingFileNames(inputFiles, log);

        // ── Build the job list ────────────────────────────────────────────────
        // Files present in inheritedFiles were completed in a prior run and are
        // pre-marked as Inherited so they are skipped without re-encoding.
        var jobs = inputFiles
            .Select(f => new FileJobRecord
            {
                InputPath  = f,
                OutputPath = VideoPathMapper.MapHandbrakeOutput(f, run.IncomingRoot, run.StagingRoot),
                Status     = inheritedFiles?.Contains(f) == true
                                 ? StepStatus.Inherited
                                 : StepStatus.Pending
            })
            .ToList();

        var inheritedCount = jobs.Count(j => j.Status == StepStatus.Inherited);
        if (inheritedCount > 0)
            log.Info($"[handbrake] {inheritedCount} file(s) inherited from prior run — skipping re-encode.");

        // Emit initial progress so the dashboard shows total count immediately
        ReportProgress(onProgress, jobs, currentFile: null);

        var failedCount  = 0;
        var stalledCount = 0;
        var stallsInARow = 0;
        var skippedCount = 0;
        var createdCount = 0;

        for (var i = 0; i < jobs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var job = jobs[i];
            var fileName = Path.GetFileName(job.InputPath);

            // Skip files that were successfully completed in the prior run
            if (job.Status == StepStatus.Inherited)
            {
                log.Info($"[handbrake] [{i + 1}/{jobs.Count}] {fileName} (inherited — skipped)");
                continue;
            }

            log.Info($"[handbrake] [{i + 1}/{jobs.Count}] {fileName}");
            log.Info($"[handbrake]   input:  {job.InputPath}");
            log.Info($"[handbrake]   output: {job.OutputPath}");

            // Mark this file as running
            jobs[i] = job with { Status = StepStatus.Running, StartedAt = DateTime.UtcNow };
            ReportProgress(onProgress, jobs, currentFile: fileName);

            // Skip if output already exists and --force not requested
            if (!options.Force && File.Exists(job.OutputPath))
            {
                log.Info($"[handbrake]   Skipping — output already exists (use --force to re-encode).");
                jobs[i] = jobs[i] with { Status = StepStatus.Skipped, CompletedAt = DateTime.UtcNow, ExitCode = 0 };
                ReportProgress(onProgress, jobs, currentFile: null);
                skippedCount++;
                continue;
            }

            // Ensure the output directory exists
            var outDir = Path.GetDirectoryName(job.OutputPath)!;
            try
            {
                Directory.CreateDirectory(outDir);
            }
            catch (Exception ex)
            {
                log.Error($"[handbrake]   Cannot create output directory {outDir}: {ex.Message}");
                jobs[i] = jobs[i] with
                {
                    Status = StepStatus.Failed, CompletedAt = DateTime.UtcNow, ExitCode = 1,
                    Error  = $"Cannot create output directory: {ex.Message}"
                };
                ReportProgress(onProgress, jobs, currentFile: null);
                failedCount++;
                continue;
            }

            // ── Resolve external subtitle (Subs/<stem>[.en].srt) ───────────────────
            var srtToEmbed = await ResolveExternalSubtitleAsync(
                job.InputPath, target, run, i, jobs.Count, log, ct);

            // Handle edge-case where folder name has a comma
            if (srtToEmbed is not null && srtToEmbed.Contains(','))
            {
                log.Error($"[handbrake]   ✗ Subtitle path contains a comma (from a folder name): {srtToEmbed}");
                log.Error("[handbrake]     HandBrake's --srt-file treats commas as a list separator. Rename the folder and re-run.");
                jobs[i] = jobs[i] with
                {
                    Status = StepStatus.Failed, CompletedAt = DateTime.UtcNow, ExitCode = 1,
                    Error  = "A folder in the subtitle path contains a comma. Rename the folder."
                };
                ReportProgress(onProgress, jobs, currentFile: null);
                failedCount++;
                await discord.NotifyAsync(
                    $"❌ HandBrake: Failed to process file ({i + 1}/{jobs.Count})",
                    $"Target: {target} | run_id={run.RunId}\nFailed file: {fileName}\n" +
                    "Reason: a folder in the subtitle path contains a comma, which HandBrake can't accept. Rename the folder.",
                    run.LogFile, ct);
                continue;
            }

            // ── Run HandBrakeCLI ──────────────────────────────────────────────
            var tmpFile = TempFileName.For(job.OutputPath);
            int rc;
            string? error;
            try
            {
                (rc, error) = await EncodeFileAsync(hbPath, job.InputPath, tmpFile, srtToEmbed, options, log, ct);
            }
            catch (OperationCanceledException)
            {
                TryDeletePartialOutput(tmpFile, log);

                // Mark the in-progress file as Cancelled before the exception propagates
                // so onProgress carries an accurate file list to the manifest.
                jobs[i] = jobs[i] with { Status = StepStatus.Cancelled, CompletedAt = DateTime.UtcNow };
                ReportProgress(onProgress, jobs, currentFile: null);
                throw;
            }

            if (rc == 0)
            {
                try
                {
                    File.Move(tmpFile, job.OutputPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    log.Error($"[handbrake]   Failed to finalize output: {ex.Message}");
                    (rc, error) = (1, $"Failed to finalize output: {ex.Message}");
                }
            }

            // Any other result, even an ordinary failure, means HandBrake is still responding.
            stallsInARow = rc == IHandbrakeRunner.StalledExitCode ? stallsInARow + 1 : 0;

            var completedAt = DateTime.UtcNow;
            if (rc == 0)
            {
                log.Info($"[handbrake]   ✓ Done: {Path.GetFileName(job.OutputPath)}");

                // Update status and persist to manifest before notifying Discord.
                // This ensures the run state is always accurate even if the notification fails.
                jobs[i] = jobs[i] with
                {
                    Status      = StepStatus.Complete, CompletedAt = completedAt, ExitCode = 0,
                    InputBytes  = TryGetSize(job.InputPath),
                    OutputBytes = TryGetSize(job.OutputPath)
                };
                createdCount++;
                ReportProgress(onProgress, jobs, currentFile: null);

                var createdTitle = $"☑️ HandBrake: Created output mp4 ({i + 1}/{jobs.Count})";
                var createdMessage = $"""
                               Target: {target} | run_id: {run.RunId}
                               Created: {Path.GetFileName(job.OutputPath)}
                               Original: {Path.GetFileName(job.InputPath)}
                               """;
                if (srtToEmbed is not null)
                    createdMessage += $"\nSubs: external {Path.GetFileName(srtToEmbed)}";
                await discord.NotifyAsync(createdTitle, createdMessage, null, ct);
            }
            else
            {
                log.Error($"[handbrake]   ✗ Failed (exit {rc}): {fileName}");

                // Remove partial output to avoid leaving a corrupt file in staging
                TryDeletePartialOutput(tmpFile, log);

                // Update status and persist before notifying Discord (same reason as above).
                jobs[i] = jobs[i] with { Status = StepStatus.Failed, CompletedAt = completedAt, ExitCode = rc, Error = error };
                failedCount++;
                if (rc == IHandbrakeRunner.StalledExitCode) stalledCount++;
                ReportProgress(onProgress, jobs, currentFile: null);

                await discord.NotifyAsync(
                    $"❌ HandBrake: Failed to process file ({i + 1}/{jobs.Count})",
                    $"Target: {target} | run_id={run.RunId}\nFailed file: {fileName}" +
                    (error is null ? "" : $"\nReason: {error}"),
                    run.LogFile, ct);

                // The files not reached yet stay Pending, so a resumed run picks them up.
                if (stallsInARow >= MaxStallsInARow) break;
            }
        }

        var gaveUp = stallsInARow >= MaxStallsInARow;

        log.Info($"[handbrake] Complete: {createdCount + skippedCount}/{jobs.Count - inheritedCount} succeeded" +
                 (failedCount > 0  ? $", {failedCount} failed"   : "") +
                 (stalledCount > 0 ? $" ({stalledCount} stalled)" : "") +
                 (inheritedCount > 0 ? $", {inheritedCount} inherited" : ""));

        if (gaveUp)
        {
            var notStarted = jobs.Count(j => j.Status == StepStatus.Pending);
            log.Error($"[handbrake] GAVE UP: {MaxStallsInARow} files in a row stalled, so the GPU or its driver " +
                      $"is probably in trouble. {notStarted} file(s) not started.");
            await discord.NotifyAsync(
                $"🛑 HandBrake: Gave up after {MaxStallsInARow} stalls in a row",
                $"Target: {target} | run_id={run.RunId}\n" +
                $"Finished: {createdCount + skippedCount + inheritedCount}/{jobs.Count}, failed: {failedCount}, not started: {notStarted}\n" +
                "The GPU or its driver is probably in trouble. Consider rebooting the server before trying again.",
                run.LogFile, ct);
            return IHandbrakeRunner.StalledExitCode;
        }

        var completeMessage = $"Target: {target} | run_id={run.RunId} | created={createdCount} skipped={skippedCount} failed={failedCount}" +
                              (stalledCount > 0 ? $" (stalled={stalledCount})" : "");
        await discord.NotifyAsync("✅ Step 1 of 3: HandBrake finished", completeMessage, run.LogFile, ct);

        return failedCount > 0 ? 1 : 0;
    }

    // ─── Filename sanitizing ──────────────────────────────────────────────────

    /// <summary>
    /// Renames incoming video files (and their Subs/ .srt files) in place so they
    /// contain no commas, using FileNameSanitizer.RemoveCommas. Returns the updated,
    /// re-sorted path list.
    /// </summary>
    private static IReadOnlyList<string> SanitizeIncomingFileNames(
        IReadOnlyList<string> inputFiles, ILogSink log)
    {
        var result = new List<string>(inputFiles.Count);

        foreach (var original in inputFiles)
        {
            var dir       = Path.GetDirectoryName(original)!;
            var cleanName = FileNameSanitizer.RemoveCommas(Path.GetFileName(original));
            var sanitized = Path.Combine(dir, cleanName);

            if (sanitized == original)
            {
                result.Add(original);
                continue;
            }

            if (File.Exists(sanitized))
            {
                log.Warn($"[handbrake] Cannot remove commas from {original}: {cleanName} already exists. Keeping original name.");
                result.Add(original);
                continue;
            }

            try
            {
                File.Move(original, sanitized);
                log.Info($"[handbrake] renamed (commas removed): {original} → {sanitized}");

                // Move matching subtitles alongside the video (same index = same suffix).
                var oldSrts = VideoPathMapper.ExternalSubtitleCandidates(original);
                var newSrts = VideoPathMapper.ExternalSubtitleCandidates(sanitized);
                for (var s = 0; s < oldSrts.Count; s++)
                {
                    if (!File.Exists(oldSrts[s])) continue;

                    if (File.Exists(newSrts[s]))
                    {
                        log.Warn($"[handbrake] Not renaming {oldSrts[s]}: {Path.GetFileName(newSrts[s])} already exists.");
                        continue;
                    }

                    File.Move(oldSrts[s], newSrts[s]);
                    log.Info($"[handbrake] renamed (commas removed): {oldSrts[s]} → {newSrts[s]}");
                }

                result.Add(sanitized);
            }
            catch (Exception ex)
            {
                // If the video move itself failed, it's still at its original path.
                // If only a subtitle move failed, the video was already renamed.
                var current = File.Exists(sanitized) ? sanitized : original;
                log.Warn($"[handbrake] Rename failed for {original}: {ex.Message}. Continuing with {current}.");
                result.Add(current);
            }
        }

        // Renaming can change sort order; keep processing deterministic (matches VideoFileScanner).
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    // ─── External subtitles ───────────────────────────────────────────────────

    /// <summary>
    /// Looks for an external subtitle at the conventional path
    /// (VideoPathMapper.ExternalSubtitleCandidates → &lt;video dir&gt;/Subs/&lt;stem&gt;.srt or .en.srt).
    ///
    /// Returns the .srt path to embed, or null if there isn't one. Three outcomes:
    ///   - SRT exists                     → return it (info log)
    ///   - Subs/ exists but no match      → null + warn log + ⚠️ Discord (likely a naming mismatch)
    ///   - no Subs/ folder at all         → null + info log (the normal case for most sources)
    ///
    /// Matching is exact/case-sensitive on Linux ("Subs", ".srt").
    /// </summary>
    private async Task<string?> ResolveExternalSubtitleAsync(
        string            inputPath,
        string            target,
        PipelineRun       run,
        int               index,
        int               total,
        ILogSink          log,
        CancellationToken ct)
    {
        var candidates = VideoPathMapper.ExternalSubtitleCandidates(inputPath);

        // First candidate that exists wins (".srt" before ".en.srt").
        // FirstOrDefault returns null when nothing matches.
        var srtPath = candidates.FirstOrDefault(File.Exists);
        if (srtPath is not null)
        {
            log.Info($"[handbrake]   subs:   external {srtPath}");
            return srtPath;
        }

        if (Directory.Exists(Path.GetDirectoryName(candidates[0])))
        {
            var expected = string.Join(" or ", candidates.Select(Path.GetFileName));
            log.Warn($"[handbrake]   subs:   {VideoPathMapper.ExternalSubsDirName}/ folder present but no {expected}");
            await discord.NotifyAsync(
                $"⚠️ HandBrake: Missing external subtitle ({index + 1}/{total})",
                $"Target: {target} | run_id={run.RunId}\n" +
                $"No {expected} in {VideoPathMapper.ExternalSubsDirName}/ for: {Path.GetFileName(inputPath)}",
                null, ct);
            return null;
        }

        log.Info("[handbrake]   subs:   none");
        return null;
    }

    // ─── Encoding ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Runs HandBrakeCLI for one file. Returns its exit code and, on failure, the reason it gave.
    /// If it stalls, it's killed and the exit code is StalledExitCode.
    /// </summary>
    private async Task<(int ExitCode, string? Error)> EncodeFileAsync(
        string                 hbPath,
        string                 inputPath,
        string                 outputPath,
        string?                externalSrt,
        HandbrakeScriptOptions options,
        ILogSink               log,
        CancellationToken      ct)
    {
        var args = BuildHandBrakeArgs(inputPath, outputPath, externalSrt, options);
        log.Info($"[handbrake]   cmd: {hbPath} {args}");

        var psi = new ProcessStartInfo(hbPath, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            WorkingDirectory       = "/"
        };

        using var process = new Process { StartInfo = psi };
        var stderrTail = new StderrTail();
        using var watchdog = new StallWatchdog(StallLimit, ct);

        // HandBrakeCLI writes encoding progress to stdout and diagnostic info to stderr.
        // We forward both to the console (same approach as the old script runners) so
        // the operator can see real-time progress in the terminal.
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            // Suppress the noisy per-frame progress lines from the log file but still
            // print them to console so the operator sees live progress in the terminal.
            Console.WriteLine(e.Data);
            watchdog.Record(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            Console.Error.WriteLine(e.Data);
            stderrTail.Add(e.Data);
            watchdog.Record(e.Data);
        };

        var elapsed = Stopwatch.StartNew();
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(watchdog.Token);
        }
        // `when` is an exception filter: a Ctrl+C doesn't match, so it falls through to the next catch.
        catch (OperationCanceledException) when (watchdog.HasStalled)
        {
            return StopStalledProcess(process, watchdog, stderrTail, elapsed.Elapsed, log);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        // Flush remaining buffered output before returning
        process.WaitForExit();
        if (process.ExitCode == 0) return (0, null);

        stderrTail.LogTo(log, "handbrake", "HandBrakeCLI");
        return (process.ExitCode, stderrTail.Reason);
    }

    /// <summary>
    /// Logs what a stalled HandBrakeCLI was doing, then kills it. Returns the result for its file.
    /// </summary>
    private static (int ExitCode, string? Error) StopStalledProcess(
        Process process, StallWatchdog watchdog, StderrTail stderrTail, TimeSpan elapsed, ILogSink log)
    {
        var silence  = FormatDuration(watchdog.SinceProgress);
        var lastLine = watchdog.LastLine ?? "(nothing)";

        log.Error($"[handbrake]   STALLED: no progress for {silence}, {FormatDuration(elapsed)} after this file started.");
        log.Error($"[handbrake]     last output: {lastLine}");
        foreach (var line in ProcessSnapshot.Describe(process))
            log.Error($"[handbrake]     {line}");

        log.Warn("[handbrake]   Killing HandBrakeCLI.");
        process.Kill(entireProcessTree: true);

        if (process.WaitForExit(KillGracePeriod))
        {
            process.WaitForExit();   // the no-arg overload also waits for the last output events
            stderrTail.LogTo(log, "handbrake", "HandBrakeCLI");
        }
        else
        {
            log.Error($"[handbrake]   HandBrakeCLI (pid {process.Id}) is still running after being killed. " +
                      "It's probably stuck in a driver. If the next files stall too, reboot the server.");
        }

        // StderrTail.Reason isn't used here: an earlier warning wouldn't explain the stall.
        return (IHandbrakeRunner.StalledExitCode, $"Stalled: no progress for {silence}. Last output: {Shorten(lastLine)}");
    }

    // ─── HandBrakeCLI argument construction ──────────────────────────────────

    /// <summary>
    /// Builds the HandBrakeCLI command-line arguments.
    ///
    /// Container choice:  MP4 (av_mp4) — matches the original handbrake_mp4 script name
    ///                    and is universally compatible.
    /// Video encoder:     x265 (HEVC) — better compression than x264 at the same quality.
    /// Quality:           CRF scale (lower = better quality, larger file).
    ///                    23 is the default for x265; the original script default was also 23.
    /// Encoder preset:    Controls encode speed vs. compression efficiency.
    ///                    "fast" is a good balance for batch processing.
    /// Audio:             Copy supported tracks verbatim; fall back to AAC for others.
    ///                    This preserves Dolby/DTS tracks when the container supports them.
    /// Subtitles:         --all-subtitles selects every subtitle track from the source and
    ///                    passes them through as selectable (soft) tracks — no forced-only
    ///                    filter, nothing burned in. This mirrors the HandBrake GUI behavior
    ///                    of "Add All Tracks" without checking "Forced Only" or "Burned In".
    ///
    ///                    MP4 container caveat: text-based subtitles (SRT, ASS) are converted
    ///                    to TX3G and embed fine. Image-based subtitles (PGS from Blu-rays,
    ///                    VOBSUB from DVDs) cannot be stored as selectable tracks in MP4 and
    ///                    will be silently dropped by HandBrake. If sources are Blu-ray rips
    ///                    with PGS subs, consider MKV output or burning them in instead.
    ///
    ///                    External SRT: when <paramref name="externalSrt"/> is non-null
    ///                    (a Subs/&lt;stem&gt;[.en].srt next to the source), it is added as one
    ///                    extra soft track alongside the embedded ones:
    ///                      --srt-file     the .srt path
    ///                      --srt-lang     eng (players label it "English")
    ///                      --srt-codeset  UTF-8, explicit so we don't rely on HandBrake's guess
    ///                    --srt-default is intentionally omitted (track is off unless chosen)
    ///                    and --srt-burn is omitted (stays selectable, not burned in).
    /// </summary>
    private static string BuildHandBrakeArgs(
        string inputPath, string outputPath, string? externalSrt, HandbrakeScriptOptions options)
    {
        // When HANDBRAKE_USE_QSV=true (set in compose.yml), use Intel Quick Sync Video
        // hardware encoding instead of software x265. QSV offloads encode to the iGPU,
        // dramatically reducing CPU usage and wall-clock time.
        //
        // Note: QSV uses different preset names (quality/balanced/speed) than x265
        // (fast/medium/slow/etc.), so we always use "balanced" when hardware is active
        // rather than forwarding options.Preset, which would be an invalid QSV preset name.
        var useQsv = string.Equals(
            Environment.GetEnvironmentVariable("HANDBRAKE_USE_QSV"),
            "true", StringComparison.OrdinalIgnoreCase);

        var encoder = useQsv ? "qsv_h265" : "x265";
        var preset  = useQsv ? "balanced"  : options.Preset;

        var parts = new List<string>
        {
            "-i", Quote(inputPath),
            "-o", Quote(outputPath),
            "--format",          "av_mp4",
            "--encoder",         encoder,
            "--quality",         options.Quality.ToString(),
            "--encoder-preset",  preset,
            // Audio: copy the most common lossy formats; fall back to AAC for anything else
            "--audio-copy-mask", "aac,ac3,eac3,truehd,dtshd,dts,mp3",
            "--audio-fallback",  "av_aac",
            "--aencoder",        "copy",
            // Subtitles: pass through all tracks as selectable options (not burned in)
            "--all-subtitles",
            // Include chapter markers if present in the source
            "--markers"
        };

        // Optional external subtitle handling
        if (externalSrt is not null)
            parts.AddRange(["--srt-file", Quote(externalSrt), "--srt-lang", "eng", "--srt-codeset", "UTF-8"]);

        return string.Join(" ", parts);
    }

    // ─── Utilities ────────────────────────────────────────────────────────────

    /// <summary>
    /// Emits a StepFileProgress snapshot to the caller.
    /// The caller (PipelineCommandHandler) writes it into the run manifest so the
    /// mt-dashboard can render a live progress bar.
    /// </summary>
    private static void ReportProgress(
        Action<StepFileProgress>? onProgress,
        List<FileJobRecord>       jobs,
        string?                   currentFile)
    {
        if (onProgress is null) return;

        // Single pass — avoids iterating the job list twice per progress update.
        var processed = 0;
        var failed    = 0;
        var skipped   = 0;
        var inherited = 0;
        foreach (var j in jobs)
        {
            if (j.Status is StepStatus.Complete or StepStatus.Failed or StepStatus.Skipped or StepStatus.Inherited) processed++;
            if (j.Status == StepStatus.Failed)   failed++;
            if (j.Status == StepStatus.Skipped)  skipped++;
            if (j.Status == StepStatus.Inherited) inherited++;
        }

        onProgress(new StepFileProgress
        {
            TotalFiles     = jobs.Count,
            ProcessedFiles = processed,
            FailedFiles    = failed,
            SkippedFiles   = skipped,
            InheritedFiles = inherited,
            CurrentFile    = currentFile,
            // Include the full file list so the dashboard can render per-file indicators.
            // For very large sets this could be trimmed, but typical media batches are
            // small enough that the full list is fine.
            Files          = jobs.AsReadOnly()
        });
    }

    /// <summary>
    /// Tries each known HandBrakeCLI path and returns the first one that exists.
    /// Also attempts to resolve via PATH by checking 'which'/'where'.
    /// </summary>
    private static string? FindHandBrakeCLI()
    {
        foreach (var path in CandidatePaths)
            if (File.Exists(path))
                return path;

        // Fall back to PATH resolution
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        foreach (var dir in pathDirs)
        {
            var candidate = Path.Combine(dir, "HandBrakeCLI");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    // Best-effort: a missing size must never fail a file that encoded successfully.
    private static long? TryGetSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Best-effort cleanup of a partially-written output file after a failed or cancelled encode.
    /// Leaves a warning in the log if deletion fails but never throws.
    /// </summary>
    private static void TryDeletePartialOutput(string outputPath, ILogSink log)
    {
        if (!File.Exists(outputPath)) return;
        try
        {
            File.Delete(outputPath);
            log.Warn($"[handbrake]   Deleted partial output: {outputPath}");
        }
        catch (Exception ex)
        {
            log.Warn($"[handbrake]   Could not delete partial output {outputPath}: {ex.Message}");
        }
    }

    private static string FormatDuration(TimeSpan t) =>
        t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds}s" : $"{t.TotalSeconds:0.#}s";

    // This ends up in the manifest and Discord, so keep it short.
    private static string Shorten(string text) =>
        text.Length <= 150 ? text : text[..150] + "…";

    private static string Quote(string path) => $"\"{path}\"";
}
