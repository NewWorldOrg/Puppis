using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class TimerBoundaryTests
{
    [Fact]
    public void ARoundThatThrowsIsHandedToWhoeverWritesItDownAndGoesNoFurther()
    {
        var thrown = new InvalidOperationException("the round broke");
        List<Exception> written = [];

        TimerBoundary.Run(() => throw thrown, written.Add);

        Assert.Same(thrown, Assert.Single(written));
    }

    [Fact]
    public void ARoundThatEndsWritesNothing()
    {
        List<Exception> written = [];
        int rounds = 0;

        TimerBoundary.Run(() => rounds++, written.Add);

        Assert.Equal(1, rounds);
        Assert.Empty(written);
    }

    [Fact]
    public void ATimerGivenTheBoundaryNeverLetsARoundThrowIntoTheTimer()
    {
        var clock = new SteppedTimeProvider(new DateTimeOffset(2026, 8, 13, 21, 0, 0, TimeSpan.Zero));
        var thrown = new IOException("the file could not be written");
        List<Exception> written = [];

        using ITimer timer = clock.CreateTimer(
            TimerBoundary.Around(() => throw thrown, written.Add),
            null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1)
        );

        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(2, written.Count);
        Assert.All(written, error => Assert.Same(thrown, error));
    }
}
