using MediaTools.Domain.FileMapping;
using MediaTools.Domain.Models;
using MediaTools.Domain.Validation;
using MediaTools.Infrastructure.Logging;
using MediaTools.Infrastructure.Notifications;
using MediaTools.Scripts;

namespace MediaTools.App.Promote;

/// <summary>
/// Native C# implementation of the promote step.
/// Replaces the old PromoteRunner that delegated to /usr/local/bin/promote.
/// </summary>
public class NativePromoteRunner(IDiscordNotifier discord) : IPromoteRunner
{
    private static readonly string[] OriginalExtensions = [".mkv", ".mp4", ".m4v"];

    public async Task<int> RunAsync(
        string                    target,
        PipelineRun               run,
        PromoteScriptOptions      options,
        Action<StepFileProgress>? onProgress,
        ILogSink                  log,
        CancellationToken         ct,
        IReadOnlySet<string>?     inheritedFiles = null)
    {
        var kindSegment = run.Kind.ToString().ToLowerInvariant();
        var archiveBase = Path.Combine(options.ArchiveRoot, kindSegment);
        var incomingBase = Path.Combine(run.IncomingRoot, kindSegment);
        var targetIsFile = File.Exists(target);
        var targetIsDir = Directory.Exists(target);
        if (!targetIsFile && !targetIsDir)
        {
            log.Error($"[promote] Target path does not exist: {target}");
            return 2;
        }

        var targetMode = targetIsFile ? TargetMode.File : TargetMode.Dir;
        var targetLabel = run.Kind == Kind.Tv ? "Show" : "Kind";
        var labelValue = run.Kind == Kind.Tv
            ? Path.GetFileName(target.TrimEnd(Path.DirectorySeparatorChar))
            : kindSegment;

        log.Info($"[promote] run_id={run.RunId}");
        log.Info($"[promote] target={target}");
        log.Info($"[promote] kind={kindSegment}");
        log.Info($"[promote] mode={targetMode.ToString().ToLowerInvariant()}");
        log.Info($"[promote] retention_days={options.RetentionDays}");
        log.Info($"[promote] overwrite={options.Overwrite}");
        log.Info($"[promote] dry_run={options.DryRun}");

        var startMessage = run.Kind == Kind.Tv
            ? $"{targetLabel}: {labelValue} | run_id={run.RunId}"
            : $"{targetLabel}: {labelValue} | run_id={run.RunId}\nTarget: {target}";
        await discord.NotifyAsync(
            "📚 Step 3 of 3: Promote to Library started",
            startMessage,
            null, ct);

        if (targetMode == TargetMode.File &&
            target.EndsWith(".norm.mp4", StringComparison.OrdinalIgnoreCase))
        {
            log.Error("[promote] Refusing to promote a .norm.mp4 file. Normalize first.");
            return 2;
        }

        var inputFiles = targetMode == TargetMode.File
            ? [target]
            : DiscoverPromoteFiles(target);

        // Files that HandBrake finished but normalize didn't. They stay where they are, and
        // the rest of the batch goes ahead without them.
        var notNormalized = targetMode == TargetMode.Dir ? FindRemainingNormFiles(target) : [];
        foreach (var f in notNormalized)
            log.Warn($"[promote] Leaving behind (not normalized): {f}");

        if (inputFiles.Count == 0 && notNormalized.Count > 0)
        {
            log.Error("[promote] Nothing to promote: every file still needs normalize.");
            var msg = $"{targetLabel}: {labelValue} | run_id={run.RunId}\nNothing to promote: {notNormalized.Count} file(s) still need normalize.";
            await discord.NotifyAsync("⚠️ Step 3 of 3: Promote to Library finished", msg, run.LogFile, ct);
            return 3;
        }

        if (inputFiles.Count == 0)
        {
            log.Warn("[promote] No final .mp4 files found to promote. Nothing to do.");
            var msg = run.Kind == Kind.Tv
                ? $"{targetLabel}: {labelValue} | run_id={run.RunId}\nNo final mp4 files found to promote. Nothing to do."
                : $"{targetLabel}: {labelValue} | run_id={run.RunId}\nNo final mp4 files found to promote. Nothing to do.\nTarget: {target}";
            await discord.NotifyAsync("⚠️ Step 3 of 3: Promote to Library finished", msg, run.LogFile, ct);
            return 0;
        }

        // Files present in inheritedFiles were completed in a prior run and are
        // pre-marked as Inherited so they are skipped without re-copying.
        var jobs = inputFiles
            .Select(f => new FileJobRecord
            {
                InputPath = f,
                OutputPath = VideoPathMapper.MapPromoteOutput(f, run.StagingRoot, run.LibraryRoot),
                Status = inheritedFiles?.Contains(f) == true
                             ? StepStatus.Inherited
                             : StepStatus.Pending
            })
            .ToList();

        var inheritedCount = jobs.Count(j => j.Status == StepStatus.Inherited);
        if (inheritedCount > 0)
            log.Info($"[promote] {inheritedCount} file(s) inherited from prior run — skipping re-copy.");

        ReportProgress(onProgress, jobs, currentFile: null);

        var failedCount = 0;
        var createdCount = 0;
        var overwrittenCount = 0;
        var promotedInputs = new List<string>(jobs.Count);

        for (var i = 0; i < jobs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var job = jobs[i];
            var fileName = Path.GetFileName(job.InputPath);

            // Skip files inherited from a prior run — already in the library
            if (job.Status == StepStatus.Inherited)
            {
                log.Info($"[promote] [{i + 1}/{jobs.Count}] {fileName} (inherited — skipped)");
                continue;
            }

            log.Info($"[promote] [{i + 1}/{jobs.Count}] {fileName}");
            log.Info($"[promote]   input:  {job.InputPath}");
            log.Info($"[promote]   output: {job.OutputPath}");

            jobs[i] = job with { Status = StepStatus.Running, StartedAt = DateTime.UtcNow };
            ReportProgress(onProgress, jobs, currentFile: fileName);

            var outputDir = Path.GetDirectoryName(job.OutputPath)!;
            try
            {
                Directory.CreateDirectory(outputDir);
            }
            catch (Exception ex)
            {
                log.Error($"[promote]   FAILED(mkdir): {outputDir} ({ex.Message})");
                failedCount++;
                jobs[i] = jobs[i] with
                {
                    Status = StepStatus.Failed, CompletedAt = DateTime.UtcNow, ExitCode = 1,
                    Error  = $"Cannot create output directory: {ex.Message}"
                };
                ReportProgress(onProgress, jobs, currentFile: null);
                continue;
            }
            var existed = File.Exists(job.OutputPath);

            if (options.DryRun)
            {
                log.Info(existed
                    ? $"[promote]   DRYRUN(overwrite): {fileName}"
                    : $"[promote]   DRYRUN: {fileName}");
                jobs[i] = jobs[i] with { Status = StepStatus.Skipped, CompletedAt = DateTime.UtcNow, ExitCode = 0 };
                ReportProgress(onProgress, jobs, currentFile: null);
                continue;
            }

            var (rc, error) = CopyToLibrary(job.InputPath, job.OutputPath, log);

            if (rc != 0)
            {
                failedCount++;
                jobs[i] = jobs[i] with { Status = StepStatus.Failed, CompletedAt = DateTime.UtcNow, ExitCode = rc, Error = error };
                ReportProgress(onProgress, jobs, currentFile: null);
                continue;
            }

            promotedInputs.Add(job.InputPath);
            jobs[i] = jobs[i] with { Status = StepStatus.Complete, CompletedAt = DateTime.UtcNow, ExitCode = 0 };
            ReportProgress(onProgress, jobs, currentFile: null);

            if (existed)
            {
                overwrittenCount++;
                log.Info($"[promote]   OVERWROTE: {fileName}");
                var overwrittenRelative = Path.GetRelativePath(run.LibraryRoot, job.OutputPath);
                var overwriteMsg = $"{targetLabel}: {labelValue} | run_id={run.RunId}\nOverwrote: {overwrittenRelative}";
                await discord.NotifyAsync("♻️ Promote: Overwrote existing library file", overwriteMsg, run.LogFile, ct);
            }
            else
            {
                createdCount++;
                log.Info($"[promote]   CREATED: {fileName}");
            }
        }

        if (failedCount > 0)
        {
            log.Error($"[promote] Promote failed for {failedCount} file(s). created={createdCount} overwritten={overwrittenCount} failed={failedCount}");
            var failMsg = run.Kind == Kind.Tv
                ? $"{targetLabel}: {labelValue} | run_id={run.RunId}\nPromote failed for {failedCount} files.\nCreated: {createdCount}, Overwritten: {overwrittenCount}, Failed: {failedCount}"
                : $"{targetLabel}: {labelValue} | run_id={run.RunId}\nPromote failed for {failedCount} files.\nCreated: {createdCount}, Overwritten: {overwrittenCount}, Failed: {failedCount}";
            await discord.NotifyAsync("❌ Step 3 of 3: Promote to Library finished with errors", failMsg, run.LogFile, ct);
            return 4;
        }

        if (options.DryRun)
        {
            log.Info("[promote] archive: DRYRUN");
            log.Info($"[promote] archive_prune: DRYRUN older_than_days={options.RetentionDays}");
            log.Info("[promote] staging_cleanup: DRYRUN");
        }
        else
        {
            // For non-TV targets the archive and cleanup passes work file-by-file, so
            // inherited files must be included alongside newly-promoted ones.  If the
            // prior run was cancelled before its own cleanup ran, their staging copies
            // and incoming originals may still be on disk and need to be swept up here.
            // For TV this list also decides which originals are done with and can be archived.
            var allInputsForPostProcessing = new List<string>(promotedInputs);
            allInputsForPostProcessing.AddRange(
                jobs.Where(j => j.Status == StepStatus.Inherited).Select(j => j.InputPath));

            var archiveRc = ArchiveIncoming(target, run, allInputsForPostProcessing, archiveBase, incomingBase, log);
            if (archiveRc != 0)
                return archiveRc;

            var prunedCount = PruneArchives(archiveBase, options.RetentionDays, log);
            if (prunedCount > 0)
            {
                var pruneMsg = run.Kind == Kind.Tv
                    ? $"{targetLabel}: {labelValue} | run_id={run.RunId}\nPruned {prunedCount} archives older than {options.RetentionDays} days."
                    : $"{targetLabel}: {labelValue} | run_id={run.RunId}\nPruned {prunedCount} archives older than {options.RetentionDays} days.";
                await discord.NotifyAsync("⚠️ Step 3 of 3: Promote to Library archive prune", pruneMsg, run.LogFile, ct);
            }

            CleanupStaging(target, targetMode, run.Kind, allInputsForPostProcessing, notNormalized.Count > 0, log);
        }

        var inheritedSuffix = (inheritedCount > 0 ? $" inherited={inheritedCount}" : "") +
                              (notNormalized.Count > 0 ? $" not_normalized={notNormalized.Count}" : "");
        var doneMsg = run.Kind == Kind.Tv
            ? $"{targetLabel}: {labelValue} | run_id={run.RunId} | created={createdCount} overwritten={overwrittenCount} failed=0{inheritedSuffix}"
            : $"{targetLabel}: {labelValue} | run_id={run.RunId} | created={createdCount} overwritten={overwrittenCount} failed=0{inheritedSuffix}";

        await discord.NotifyAsync("✅ Step 3 of 3: Promote to Library finished", doneMsg, run.LogFile, ct);
        return 0;
    }

    private static List<string> FindRemainingNormFiles(string target) =>
        Directory.EnumerateFiles(target, "*.norm.mp4", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).StartsWith("._", StringComparison.Ordinal) && !TempFileName.IsTemp(f))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

    private static List<string> DiscoverPromoteFiles(string target) =>
        Directory.EnumerateFiles(target, "*.mp4", SearchOption.AllDirectories)
            .Where(f =>
            {
                var file = Path.GetFileName(f);
                return !file.StartsWith("._", StringComparison.Ordinal) &&
                       !TempFileName.IsTemp(f) &&
                       !file.EndsWith(".norm.mp4", StringComparison.OrdinalIgnoreCase) &&
                       !file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) &&
                       !file.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

    private static (int ExitCode, string? Error) CopyToLibrary(string src, string dest, ILogSink log)
    {
        var tmp = $"{dest}.tmp.{Environment.ProcessId}";
        try
        {
            File.Copy(src, tmp, overwrite: true);
            File.Move(tmp, dest, overwrite: true);
            return (0, null);
        }
        catch (Exception ex)
        {
            TryDelete(tmp);
            log.Error($"[promote]   FAILED(copy): {src} -> {dest} ({ex.Message})");
            return (1, $"Copy failed: {ex.Message}");
        }
    }

    private static int ArchiveIncoming(
        string target,
        PipelineRun run,
        List<string> promotedInputs,
        string archiveBase,
        string incomingBase,
        ILogSink log)
    {
        if (!Directory.Exists(incomingBase))
        {
            log.Info("[promote] archive: SKIPPED (incoming folder not found)");
            return 0;
        }

        var archiveDir = Path.Combine(archiveBase, $"_archived-{run.RunId}");
        Directory.CreateDirectory(archiveDir);

        try
        {
            if (run.Kind == Kind.Tv)
            {
                var showName = Path.GetFileName(target.TrimEnd(Path.DirectorySeparatorChar));
                var incomingShowRoot = Path.Combine(incomingBase, showName);
                if (!Directory.Exists(incomingShowRoot))
                {
                    log.Info("[promote] archive: SKIPPED (incoming show folder not found)");
                    return 0;
                }

                var keep = FindUnfinishedOriginals(incomingShowRoot, run, promotedInputs);
                foreach (var f in keep)
                    log.Warn($"[promote] archive: keeping in incoming (not promoted): {f}");

                // Copy everything first and delete afterwards, so a failed copy loses nothing.
                var archived = Directory.EnumerateFiles(incomingShowRoot, "*", SearchOption.AllDirectories)
                    .Where(f => !keep.Contains(f))
                    .ToList();
                CopyFiles(archived, incomingShowRoot, archiveDir);

                if (keep.Count == 0)
                {
                    Directory.Delete(incomingShowRoot, recursive: true);
                }
                else
                {
                    archived.ForEach(File.Delete);
                    DeleteEmptyDirectories(incomingShowRoot, stopAt: incomingShowRoot);
                }

                log.Info($"[promote] archive: OK -> {archiveDir}");
                return 0;
            }

            var stageKindRoot = Path.Combine(run.StagingRoot, run.Kind.ToString().ToLowerInvariant());

            foreach (var staged in promotedInputs)
            {
                var relativeMp4 = Path.GetRelativePath(stageKindRoot, staged);
                if (!TryFindIncomingOriginal(relativeMp4, incomingBase, out var original))
                {
                    log.Warn($"[promote] archive: WARN no incoming original found for staged_rel={relativeMp4}");
                    continue;
                }

                var relativeOriginal = Path.GetRelativePath(incomingBase, original);
                var relativeDir = Path.GetDirectoryName(relativeOriginal);
                var archiveDestDir = string.IsNullOrEmpty(relativeDir)
                    ? archiveDir
                    : Path.Combine(archiveDir, relativeDir);

                Directory.CreateDirectory(archiveDestDir);
                var archiveDest = Path.Combine(archiveDestDir, Path.GetFileName(original));
                File.Copy(original, archiveDest, overwrite: true);
                File.Delete(original);
                log.Info($"[promote] archive: OK original -> {archiveDest}");
            }

            DeleteEmptyDirectories(incomingBase, stopAt: incomingBase);
            log.Info($"[promote] archive: OK -> {archiveDir}");
            return 0;
        }
        catch (Exception ex)
        {
            log.Error($"[promote] archive: FAILED ({ex.Message})");
            return 5;
        }
    }

    /// <summary>
    /// Finds a show's originals that didn't make it to the library, plus their external subtitles.
    ///
    /// It works backwards from what was promoted instead of from a list of failures, so it doesn't
    /// matter which step let a file down, or whether that happened in this run.
    /// </summary>
    private static HashSet<string> FindUnfinishedOriginals(
        string incomingShowRoot, PipelineRun run, IEnumerable<string> promotedInputs)
    {
        var promoted = promotedInputs.ToHashSet(StringComparer.Ordinal);

        var unfinished = Directory.EnumerateFiles(incomingShowRoot, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).StartsWith('.') &&
                        TargetValidator.VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .Where(f => !promoted.Contains(VideoPathMapper.MapNormalizeOutput(
                VideoPathMapper.MapHandbrakeOutput(f, run.IncomingRoot, run.StagingRoot))))
            .ToList();

        // SelectMany flattens the lists: each video contributes itself and its possible subtitles.
        return unfinished
            .SelectMany(f => VideoPathMapper.ExternalSubtitleCandidates(f).Prepend(f))
            .Where(File.Exists)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static int PruneArchives(string archiveBase, int retentionDays, ILogSink log)
    {
        if (!Directory.Exists(archiveBase))
        {
            log.Info("[promote] archive_prune: none (no archive dir)");
            return 0;
        }

        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        var pruned = 0;

        foreach (var dir in Directory.EnumerateDirectories(archiveBase))
        {
            var name = Path.GetFileName(dir);
            if (!name.StartsWith("_archived-", StringComparison.Ordinal))
                continue;

            var lastWrite = Directory.GetLastWriteTimeUtc(dir);
            if (lastWrite >= cutoff)
                continue;

            Directory.Delete(dir, recursive: true);
            pruned++;
        }

        log.Info($"[promote] archive_prune: removed={pruned} older_than_days={retentionDays}");
        return pruned;
    }

    private static void CleanupStaging(
        string target,
        TargetMode targetMode,
        Kind kind,
        List<string> promotedInputs,
        bool filesLeftBehind,
        ILogSink log)
    {
        var deletedFiles = 0;
        foreach (var f in promotedInputs)
        {
            try
            {
                if (!File.Exists(f)) continue;
                File.Delete(f);
                deletedFiles++;
            }
            catch (Exception ex)
            {
                log.Warn($"[promote] staging_cleanup: failed to delete {f}: {ex.Message}");
            }
        }

        // Files that still need normalize stay in staging, so running the show again doesn't
        // have to encode them again. Then only the promoted files and empty folders go.
        if (kind == Kind.Tv && !filesLeftBehind)
        {
            try
            {
                if (Directory.Exists(target))
                    Directory.Delete(target, recursive: true);
            }
            catch (Exception ex)
            {
                log.Warn($"[promote] staging_cleanup: failed to remove show root {target}: {ex.Message}");
            }

            log.Info($"[promote] staging_cleanup: deleted_files={deletedFiles} (final mp4s)");
            log.Info($"[promote] staging_cleanup: removing_show_root={target}");
            return;
        }

        var cleanupRoot = targetMode == TargetMode.Dir
            ? target
            : Path.GetDirectoryName(target) ?? target;

        foreach (var promoted in promotedInputs)
            DeleteEmptyParents(Path.GetDirectoryName(promoted), cleanupRoot);

        log.Info($"[promote] staging_cleanup: deleted_files={deletedFiles} (final mp4s)");
    }

    private static bool TryFindIncomingOriginal(string relativeMp4, string incomingBase, out string originalPath)
    {
        var relativeDir = Path.GetDirectoryName(relativeMp4);
        var stem = Path.GetFileNameWithoutExtension(relativeMp4);
        var searchDir = string.IsNullOrEmpty(relativeDir)
            ? incomingBase
            : Path.Combine(incomingBase, relativeDir);

        foreach (var ext in OriginalExtensions)
        {
            var candidate = Path.Combine(searchDir, stem + ext);
            if (File.Exists(candidate))
            {
                originalPath = candidate;
                return true;
            }
        }

        originalPath = string.Empty;
        return false;
    }

    private static void CopyFiles(IEnumerable<string> files, string srcDir, string destDir)
    {
        foreach (var file in files)
        {
            var dest = Path.Combine(destDir, Path.GetRelativePath(srcDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static void DeleteEmptyDirectories(string root, string stopAt)
    {
        var dirs = Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .OrderByDescending(d => d.Length)
            .ToList();

        foreach (var dir in dirs)
        {
            if (string.Equals(dir, stopAt, StringComparison.Ordinal))
                continue;

            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
    }

    private static void DeleteEmptyParents(string? startDir, string stopAtExclusive)
    {
        var current = startDir;
        while (!string.IsNullOrEmpty(current) &&
               !string.Equals(current, stopAtExclusive, StringComparison.Ordinal))
        {
            if (Directory.EnumerateFileSystemEntries(current).Any())
                break;

            Directory.Delete(current);
            current = Path.GetDirectoryName(current);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best effort cleanup
        }
    }

    private static void ReportProgress(
        Action<StepFileProgress>? onProgress,
        List<FileJobRecord> jobs,
        string? currentFile)
    {
        if (onProgress is null) return;

        var processed = 0;
        var failed    = 0;
        var skipped   = 0;
        var inherited = 0;
        foreach (var job in jobs)
        {
            if (job.Status is StepStatus.Complete or StepStatus.Failed or StepStatus.Skipped or StepStatus.Inherited) processed++;
            if (job.Status == StepStatus.Failed)    failed++;
            if (job.Status == StepStatus.Skipped)   skipped++;
            if (job.Status == StepStatus.Inherited) inherited++;
        }

        onProgress(new StepFileProgress
        {
            TotalFiles     = jobs.Count,
            ProcessedFiles = processed,
            FailedFiles    = failed,
            SkippedFiles   = skipped,
            InheritedFiles = inherited,
            CurrentFile    = currentFile,
            Files          = jobs.AsReadOnly()
        });
    }
}
