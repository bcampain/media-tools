using FluentAssertions;
using MediaTools.App.Handbrake;
using MediaTools.Domain.Models;
using MediaTools.Infrastructure.Manifests;

namespace MediaTools.App.Tests;

/// <summary>
/// Checks the run manifest on disk, because mt-dashboard and mt-bloodpanel read that JSON.
/// Its field names are a contract with them, so a rename here should fail a test.
///
/// IDisposable is xUnit's teardown hook: it makes a new instance of this class for every
/// test, so each one gets its own temp folder and cleans it up afterwards.
/// </summary>
public sealed class ManifestFileDetailsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mt-manifest-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static PipelineRunManifest ManifestWith(params FileJobRecord[] files) => new()
    {
        RunId = "run1", StartedAt = DateTime.UnixEpoch, Kind = "tv", TargetMode = "dir",
        Target = "/incoming/tv/Show", StagingTarget = "/staging/tv/Show", LogFile = "/logs/run1.log",
        Status = RunStatus.Failed, StepsPlanned = ["handbrake"],
        Steps =
        [
            new StepRecord
            {
                Name = "handbrake", Status = StepStatus.Failed,
                FileProgress = new StepFileProgress
                {
                    TotalFiles = files.Length, ProcessedFiles = files.Length, FailedFiles = 1, Files = files
                }
            }
        ]
    };

    private static FileJobRecord Job(string name, StepStatus status) => new()
    {
        InputPath = $"/incoming/tv/Show/{name}.mkv", OutputPath = $"/staging/tv/Show/{name}.norm.mp4", Status = status
    };

    [Fact]
    public void Write_SavesErrorAndSizes_InSnakeCase()
    {
        new ManifestWriter(_dir).Write(ManifestWith(
            Job("good", StepStatus.Complete) with { InputBytes = 1000, OutputBytes = 380 },
            Job("bad", StepStatus.Failed) with { Error = "No title found." }));

        var json = File.ReadAllText(Path.Combine(_dir, "run1.json"));

        json.Should().Contain("\"input_bytes\": 1000");
        json.Should().Contain("\"output_bytes\": 380");
        json.Should().Contain("\"error\": \"No title found.\"");
    }

    [Fact]
    public void Write_LeavesOutDetailsThatArentKnown()
    {
        new ManifestWriter(_dir).Write(ManifestWith(Job("old", StepStatus.Complete)));

        var json = File.ReadAllText(Path.Combine(_dir, "run1.json"));

        json.Should().NotContain("input_bytes");
        json.Should().NotContain("\"error\"");
    }

    [Fact]
    public void Resume_KeepsFinishedFiles_ButNotTheOneThatWasCutOff()
    {
        new ManifestWriter(_dir).Write(ManifestWith(
            Job("done", StepStatus.Complete),
            Job("cutoff", StepStatus.Cancelled),
            Job("killed", StepStatus.Running),
            Job("waiting", StepStatus.Pending)));
        var resume = new RunResumeService(_dir);

        var prior = resume.LoadCandidate("run1", out _);

        resume.GetInheritedInputPaths(prior!, "handbrake")
            .Should().Equal("/incoming/tv/Show/done.mkv");
    }

    [Fact]
    public void HandbrakeTempFile_IsInvisibleToLaterSteps()
    {
        // normalize picks up *.norm.mp4, and promote ignores *.tmp.mp4. If this name ever
        // matched the first rule, a half-encoded file could move on down the pipeline.
        var tmp = NativeHandbrakeRunner.BuildTmpPath("/staging/movies/Alien.norm.mp4");

        tmp.EndsWith(".norm.mp4").Should().BeFalse();
        tmp.EndsWith(".tmp.mp4").Should().BeTrue();
    }
}
