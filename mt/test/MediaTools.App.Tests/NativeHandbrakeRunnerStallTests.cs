using System.Diagnostics;
using FluentAssertions;
using MediaTools.App.FileSystem;
using MediaTools.App.Handbrake;
using MediaTools.Domain.Models;
using MediaTools.Infrastructure.Logging;
using MediaTools.Infrastructure.Notifications;
using MediaTools.Scripts;

namespace MediaTools.App.Tests;

/// <summary>
/// Runs the real runner against a stand-in for HandBrakeCLI: a small shell script that hangs on
/// any file with "hang" in its name. This covers what a unit test can't, such as whether the
/// process really gets killed. It needs /bin/sh, so it runs on macOS and Linux.
/// </summary>
public sealed class NativeHandbrakeRunnerStallTests : IDisposable
{
    // The runner calls it as: -i <input> -o <output> ..., so $2 and $4 are the two paths.
    // The hung branch leaves a partial file and a child process behind, as a real one might.
    private const string FakeHandBrake = """
        #!/bin/sh
        echo "libhb: scan thread found 1 valid title(s)" >&2
        echo "data" > "$4"
        case "$2" in
          *hang*) echo $$ > "$(dirname "$0")/pid"; sleep 60 ;;
        esac
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("mt-stall-").FullName;
    private string Incoming => Path.Combine(_dir, "incoming");
    private string Staging  => Path.Combine(_dir, "staging");
    private string Show     => Path.Combine(Incoming, "tv", "Show");

    private readonly RecordingLog _log = new();
    private StepFileProgress? _last;

    public NativeHandbrakeRunnerStallTests()
    {
        Directory.CreateDirectory(Show);
        var script = Path.Combine(_dir, "fake-handbrake");
        File.WriteAllText(script, FakeHandBrake);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class RecordingLog : ILogSink
    {
        public List<string> Lines { get; } = [];
        public void Info(string message)  => Lines.Add(message);
        public void Warn(string message)  => Lines.Add(message);
        public void Error(string message) => Lines.Add(message);
    }

    private sealed class NullDiscord : IDiscordNotifier
    {
        public Task<int> NotifyAsync(string title, string message, string? logPath, CancellationToken ct) => Task.FromResult(0);
    }

    private Task<int> Run(TimeSpan stallLimit, CancellationToken ct = default)
    {
        var runner = new NativeHandbrakeRunner(new VideoFileScanner(), new NullDiscord())
        {
            StallLimit            = stallLimit,
            HandBrakePathOverride = Path.Combine(_dir, "fake-handbrake")
        };
        var run = new PipelineRun(
            RunId: "run1", StartedAt: DateTime.UtcNow, TargetMode: TargetMode.Dir, Kind: Kind.Tv,
            StagingRoot: Staging, LibraryRoot: Path.Combine(_dir, "library"), IncomingRoot: Incoming,
            LogFile: Path.Combine(_dir, "run.log"));
        var options = new HandbrakeScriptOptions(Quality: 23, Preset: "fast", MaxDepth: 3, Force: false, DryRun: false);

        return runner.RunAsync(Show, run, options, p => _last = p, _log, ct);
    }

    private void AddEpisode(string name) => File.WriteAllText(Path.Combine(Show, name), "video");

    private bool HungProcessIsGone()
    {
        var pid = int.Parse(File.ReadAllText(Path.Combine(_dir, "pid")));
        try { return Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return true; }   // no such process
    }

    [Fact]
    public async Task StalledFile_IsKilledAndFailed_AndTheNextOneStillRuns()
    {
        AddEpisode("E01 hang.mkv");
        AddEpisode("E02 fine.mkv");

        var rc = await Run(TimeSpan.FromSeconds(1));

        rc.Should().Be(1);
        _last!.Files![0].Status.Should().Be(StepStatus.Failed);
        _last.Files[0].ExitCode.Should().Be(IHandbrakeRunner.StalledExitCode);
        _last.Files[0].Error.Should().StartWith("Stalled: no progress for")
            .And.EndWith("Last output: libhb: scan thread found 1 valid title(s)");
        _last.Files[1].Status.Should().Be(StepStatus.Complete);

        HungProcessIsGone().Should().BeTrue();
        Directory.GetFiles(Staging, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName).Should().Equal("E02 fine.norm.mp4");   // no _tmp_ file left behind
    }

    [Fact]
    public async Task Stall_LogsWhatIsNeededToDiagnoseIt()
    {
        AddEpisode("E01 hang.mkv");

        await Run(TimeSpan.FromSeconds(1));

        _log.Lines.Should().Contain(l => l.Contains("STALLED: no progress for"));
        _log.Lines.Should().Contain(l => l.Contains("last output: libhb: scan thread found 1 valid title(s)"));
        _log.Lines.Should().Contain(l => l.Contains("CPU time used"));
        _log.Lines.Should().Contain(l => l.Contains("1 failed (1 stalled)"));
    }

    [Fact]
    public async Task ThreeStallsInARow_GivesUp_AndLeavesTheRestPending()
    {
        AddEpisode("E01 fine.mkv");
        AddEpisode("E02 hang.mkv");
        AddEpisode("E03 hang.mkv");
        AddEpisode("E04 hang.mkv");
        AddEpisode("E05 fine.mkv");

        var rc = await Run(TimeSpan.FromSeconds(1));

        rc.Should().Be(IHandbrakeRunner.StalledExitCode);
        _last!.Files!.Select(f => f.Status).Should().Equal(
            StepStatus.Complete, StepStatus.Failed, StepStatus.Failed, StepStatus.Failed, StepStatus.Pending);
        _log.Lines.Should().Contain(l => l.Contains("GAVE UP") && l.Contains("1 file(s) not started"));
    }

    [Fact]
    public async Task StallsWithASuccessBetweenThem_DontGiveUp()
    {
        // Three stalls in total, but never three in a row.
        AddEpisode("E01 hang.mkv");
        AddEpisode("E02 hang.mkv");
        AddEpisode("E03 fine.mkv");
        AddEpisode("E04 hang.mkv");
        AddEpisode("E05 fine.mkv");

        var rc = await Run(TimeSpan.FromSeconds(1));

        rc.Should().Be(1);
        _last!.Files![4].Status.Should().Be(StepStatus.Complete);
    }

    [Fact]
    public async Task CtrlC_DuringAnEncode_StillCancelsTheRun()
    {
        AddEpisode("E01 hang.mkv");
        using var user = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        // The stall limit is far away, so only the user's token can end this.
        var act = () => Run(TimeSpan.FromMinutes(5), user.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _last!.Files![0].Status.Should().Be(StepStatus.Cancelled);
        _log.Lines.Should().NotContain(l => l.Contains("STALLED"));
    }
}
