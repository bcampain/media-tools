using FluentAssertions;
using MediaTools.App.Normalize;
using MediaTools.App.Processes;
using MediaTools.Infrastructure.Logging;

namespace MediaTools.App.Tests;

/// <summary>
/// Tests for StderrTail, which keeps the end of a tool's stderr and picks out why it failed.
///
/// The error lines below are copied from real HandBrakeCLI and ffmpeg failures. Testing
/// against real output is worth the extra effort for parsers: made-up samples tend to match
/// whatever the code already does.
/// </summary>
public class StderrTailTests
{
    // A hand-rolled "spy" test double: records what was logged so tests can assert on it.
    // Same no-mocking-library approach as the null stubs in PipelineCommandHandlerTests.
    private sealed class RecordingLogSink : ILogSink
    {
        public List<string> Errors { get; } = [];
        public void Info(string message)  { }
        public void Warn(string message)  { }
        public void Error(string message) => Errors.Add(message);
    }

    // ── Kept lines ───────────────────────────────────────────────────────────

    [Fact]
    public void OverCapacity_KeepsOnlyNewestLines()
    {
        var tail  = new StderrTail();
        var total = StderrTail.MaxLines + 10;

        for (var i = 1; i <= total; i++)
            tail.Add($"line {i}");

        tail.Lines.Should().HaveCount(StderrTail.MaxLines);
        tail.Lines.First().Should().Be("line 11");          // oldest 10 were dropped
        tail.Lines.Last().Should().Be($"line {total}");     // newest is kept
    }

    [Fact]
    public void SkipsNoise_KeepsErrors()
    {
        var tail = new StderrTail(NativeNormalizeRunner.IsFfmpegProgressLine);

        tail.Add("size=    2048kB time=00:01:00.00 bitrate= 279.6kbits/s");
        tail.Add("[aac @ 0x55d0] Input contains (near) NaN/+-Inf");
        tail.Add("frame= 1234 fps=250 q=-1.0");

        tail.Lines.Should().Equal("[aac @ 0x55d0] Input contains (near) NaN/+-Inf");
    }

    [Fact]
    public void LogTo_WritesHeaderThenLines()
    {
        var tail = new StderrTail();
        tail.Add("Conversion failed!");
        var log = new RecordingLogSink();

        tail.LogTo(log, "normalize", "ffmpeg");

        log.Errors.Should().Equal(
            "[normalize]   ffmpeg stderr (tail):",
            "[normalize]     Conversion failed!");
    }

    [Fact]
    public void LogTo_Empty_WritesNothing()
    {
        // No stray header when the tool failed without printing anything useful.
        var log = new RecordingLogSink();

        new StderrTail().LogTo(log, "normalize", "ffmpeg");

        log.Errors.Should().BeEmpty();
    }

    // ── Reason ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("No title found.", "No title found.")]
    [InlineData("ERROR: Failure to initialise thread 'SRT Subtitle Decoder'",
                "Failure to initialise thread 'SRT Subtitle Decoder'")]
    [InlineData("[17:33:32] scan: unrecognized file type", "scan: unrecognized file type")]
    [InlineData("[aac @ 0x55d0] [error] Invalid data found", "Invalid data found")]
    public void ParseReason_StripsPrefixes(string line, string expected)
    {
        StderrTail.ParseReason(line).Should().Be(expected);
    }

    [Theory]
    [InlineData("Encode failed (error 3).")]
    [InlineData("Conversion failed!")]
    [InlineData("[17:33:32] aac-decoder done: 0 frames, 0 decoder errors")]
    [InlineData("[17:33:32] libhb: work result = 3")]
    [InlineData("HandBrake has exited.")]
    public void ParseReason_IgnoresLinesThatDontExplain(string line)
    {
        StderrTail.ParseReason(line).Should().BeNull();
    }

    [Fact]
    public void Reason_SurvivesBeingPushedOutOfTheBuffer()
    {
        var tail = new StderrTail();
        tail.Add("ERROR: avio_open2 failed, errno -2");

        for (var i = 0; i < StderrTail.MaxLines + 5; i++)
            tail.Add("[17:33:33] vfr: 0 frames output, 0 dropped");

        tail.Reason.Should().Be("avio_open2 failed, errno -2");
    }

    [Fact]
    public void ParseReason_CutsVeryLongLines()
    {
        var reason = StderrTail.ParseReason("error " + new string('x', 1000));

        reason!.Length.Should().Be(StderrTail.MaxReasonLength + 1);   // + 1 for the ellipsis
    }
}
