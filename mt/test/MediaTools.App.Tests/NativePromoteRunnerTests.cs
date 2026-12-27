using FluentAssertions;
using MediaTools.App.Promote;
using MediaTools.Domain.Models;
using MediaTools.Infrastructure.Logging;
using MediaTools.Infrastructure.Notifications;
using MediaTools.Scripts;

namespace MediaTools.App.Tests;

/// <summary>
/// Tests for what promote moves, keeps and deletes when part of a batch failed.
///
/// These run the real runner on real files in a temp folder. That's closer to an integration
/// test than a unit test, and it fits here: the risk is losing a file, and a fake file system
/// would only prove that the fake was told the right things.
/// </summary>
public sealed class NativePromoteRunnerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mt-promote-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class SilentLog : ILogSink
    {
        public void Info(string message)  { }
        public void Warn(string message)  { }
        public void Error(string message) { }
    }

    private sealed class SilentNotifier : IDiscordNotifier
    {
        public Task<int> NotifyAsync(string title, string message, string? logPath, CancellationToken ct)
            => Task.FromResult(0);
    }

    private void Make(params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(_root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }
    }

    private bool Has(string file) => File.Exists(Path.Combine(_root, file));

    private Task<int> PromoteAsync(Kind kind, string target)
    {
        Directory.CreateDirectory(Path.Combine(_root, "library"));
        var run = new PipelineRun(
            RunId: "r1", StartedAt: DateTime.UtcNow, TargetMode: TargetMode.Dir, Kind: kind,
            StagingRoot: Path.Combine(_root, "staging"), LibraryRoot: Path.Combine(_root, "library"),
            IncomingRoot: Path.Combine(_root, "incoming"), LogFile: Path.Combine(_root, "run.log"));
        var options = new PromoteScriptOptions(
            RetentionDays: 30, Overwrite: false, DryRun: false, ArchiveRoot: Path.Combine(_root, "archive"));

        return new NativePromoteRunner(new SilentNotifier())
            .RunAsync(Path.Combine(_root, target), run, options, onProgress: null, new SilentLog(), CancellationToken.None);
    }

    [Fact]
    public async Task Tv_NormalizeFailure_PromotesTheRest_AndKeepsTheFailedEpisode()
    {
        Make("incoming/tv/Show/Season 1/S01E01.mkv", "incoming/tv/Show/Season 1/S01E02.mkv",
             "incoming/tv/Show/Season 1/Subs/S01E01.srt", "incoming/tv/Show/Season 1/Subs/S01E02.en.srt",
             "incoming/tv/Show/poster.jpg",
             "staging/tv/Show/Season 1/S01E01.mp4", "staging/tv/Show/Season 1/S01E02.norm.mp4");

        (await PromoteAsync(Kind.Tv, "staging/tv/Show")).Should().Be(0);

        Has("library/tv/Show/Season 1/S01E01.mp4").Should().BeTrue();
        Has("library/tv/Show/Season 1/S01E02.norm.mp4").Should().BeFalse();

        // Everything needed to try the failed episode again is still there.
        Has("incoming/tv/Show/Season 1/S01E02.mkv").Should().BeTrue();
        Has("incoming/tv/Show/Season 1/Subs/S01E02.en.srt").Should().BeTrue();
        Has("staging/tv/Show/Season 1/S01E02.norm.mp4").Should().BeTrue();

        // The rest is archived and gone from incoming and staging.
        Has("archive/tv/_archived-r1/Season 1/S01E01.mkv").Should().BeTrue();
        Has("archive/tv/_archived-r1/Season 1/Subs/S01E01.srt").Should().BeTrue();
        Has("archive/tv/_archived-r1/poster.jpg").Should().BeTrue();
        Has("archive/tv/_archived-r1/Season 1/S01E02.mkv").Should().BeFalse();
        Has("incoming/tv/Show/Season 1/S01E01.mkv").Should().BeFalse();
        Has("staging/tv/Show/Season 1/S01E01.mp4").Should().BeFalse();
    }

    [Fact]
    public async Task Tv_HandbrakeFailure_KeepsTheFailedEpisode()
    {
        // A file that failed in handbrake leaves nothing in staging.
        Make("incoming/tv/Show/Season 1/S01E01.mkv", "incoming/tv/Show/Season 2/S02E01.mkv",
             "staging/tv/Show/Season 1/S01E01.mp4");

        (await PromoteAsync(Kind.Tv, "staging/tv/Show")).Should().Be(0);

        Has("incoming/tv/Show/Season 2/S02E01.mkv").Should().BeTrue();
        Directory.Exists(Path.Combine(_root, "incoming/tv/Show/Season 1")).Should().BeFalse();
        Directory.Exists(Path.Combine(_root, "staging/tv/Show")).Should().BeFalse();
    }

    [Fact]
    public async Task Tv_NoFailures_ArchivesTheWholeShow()
    {
        Make("incoming/tv/Show/Season 1/S01E01.mkv", "incoming/tv/Show/notes.txt",
             "staging/tv/Show/Season 1/S01E01.mp4");

        (await PromoteAsync(Kind.Tv, "staging/tv/Show")).Should().Be(0);

        Directory.Exists(Path.Combine(_root, "incoming/tv/Show")).Should().BeFalse();
        Directory.Exists(Path.Combine(_root, "staging/tv/Show")).Should().BeFalse();
        Has("archive/tv/_archived-r1/Season 1/S01E01.mkv").Should().BeTrue();
        Has("archive/tv/_archived-r1/notes.txt").Should().BeTrue();
    }

    [Fact]
    public async Task Movies_NormalizeFailure_PromotesTheRest_AndKeepsTheFailedMovie()
    {
        Make("incoming/movies/Good.mkv", "incoming/movies/Bad.mkv",
             "staging/movies/Good.mp4", "staging/movies/Bad.norm.mp4");

        (await PromoteAsync(Kind.Movies, "staging/movies")).Should().Be(0);

        Has("library/movies/Good.mp4").Should().BeTrue();
        Has("archive/movies/_archived-r1/Good.mkv").Should().BeTrue();
        Has("incoming/movies/Bad.mkv").Should().BeTrue();
        Has("staging/movies/Bad.norm.mp4").Should().BeTrue();
    }

    [Fact]
    public async Task NothingNormalized_ReportsIt_AndMovesNothing()
    {
        Make("incoming/tv/Show/S01E01.mkv", "staging/tv/Show/S01E01.norm.mp4");

        (await PromoteAsync(Kind.Tv, "staging/tv/Show")).Should().Be(3);

        Has("incoming/tv/Show/S01E01.mkv").Should().BeTrue();
        Has("staging/tv/Show/S01E01.norm.mp4").Should().BeTrue();
    }
}
