using FluentAssertions;
using MediaTools.App.Processes;

namespace MediaTools.App.Tests;

/// <summary>
/// Tests for the stall countdown on its own, with no process involved.
///
/// These wait on a real clock, so they use short limits with wide margins. A test whose timing
/// is too tight becomes "flaky": it fails now and then on a busy machine with nothing wrong.
/// </summary>
public class StallWatchdogTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Long  = TimeSpan.FromMinutes(1);

    // Finishes when the token is cancelled, or fails the test after 10 seconds.
    private static async Task WaitForCancel(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource();
        await using var _ = token.Register(() => cancelled.TrySetResult());
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Silence_IsAStall()
    {
        using var dog = new StallWatchdog(Short, CancellationToken.None);

        await WaitForCancel(dog.Token);

        dog.HasStalled.Should().BeTrue();
        dog.LastLine.Should().BeNull();
    }

    [Fact]
    public async Task RepeatingTheSameLine_IsAStall()
    {
        using var dog = new StallWatchdog(Short, CancellationToken.None);

        // Prints far more often than the limit, but the percentage never moves.
        for (var i = 0; i < 200 && !dog.Token.IsCancellationRequested; i++)
        {
            dog.Record("Encoding: task 1 of 1, 40.00 %");
            await Task.Delay(20);
        }

        dog.HasStalled.Should().BeTrue();
        dog.LastLine.Should().Be("Encoding: task 1 of 1, 40.00 %");
    }

    [Fact]
    public async Task ChangingOutput_KeepsItAlive()
    {
        using var dog = new StallWatchdog(TimeSpan.FromSeconds(1), CancellationToken.None);

        for (var i = 0; i < 20; i++)   // about 2 seconds, twice the limit
        {
            dog.Record($"Encoding: task 1 of 1, {i}.00 %");
            await Task.Delay(100);
        }

        dog.HasStalled.Should().BeFalse();
    }

    [Fact]
    public void CtrlC_IsNotAStall()
    {
        using var user = new CancellationTokenSource();
        using var dog  = new StallWatchdog(Long, user.Token);

        user.Cancel();

        dog.Token.IsCancellationRequested.Should().BeTrue();
        dog.HasStalled.Should().BeFalse();
    }

    [Fact]
    public void Record_AfterDispose_DoesNothing()
    {
        var dog = new StallWatchdog(Long, CancellationToken.None);
        dog.Dispose();

        // Output events can arrive late. An exception on that thread would crash mt.
        dog.Invoking(d => d.Record("late line")).Should().NotThrow();
    }
}
