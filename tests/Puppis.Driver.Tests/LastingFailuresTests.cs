using Puppis.Driver.Logs;

namespace Puppis.Driver.Tests;

public sealed class LastingFailuresTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AFailureIsNewOnceAndAgainWhenItsReasonChangesOrAfterItPassed()
    {
        var failures = new LastingFailures();

        Assert.True(failures.IsNew("a", "first"));
        Assert.False(failures.IsNew("a", "first"));
        Assert.True(failures.IsNew("a", "second"));
        Assert.True(failures.Passed("a"));
        Assert.False(failures.Passed("a"));
        Assert.True(failures.IsNew("a", "second"));
    }

    [Fact]
    public void NoMoreNamesAreRememberedThanAskedForAndTheOneHeardFromLongestAgoIsDropped()
    {
        var failures = new LastingFailures(atMost: 3);

        Assert.True(failures.IsNew("a", "refused"));
        Assert.True(failures.IsNew("b", "refused"));
        Assert.True(failures.IsNew("c", "refused"));
        Assert.False(failures.IsNew("a", "refused"));
        Assert.True(failures.IsNew("d", "refused"));

        Assert.Equal(3, failures.Remembered);
        Assert.False(failures.IsNew("a", "refused"));
        Assert.False(failures.IsNew("c", "refused"));
        Assert.False(failures.IsNew("d", "refused"));
        Assert.True(failures.IsNew("b", "refused"));
        Assert.Equal(3, failures.Remembered);
    }

    [Fact]
    public void AFloodOfNamesNeverGrowsWhatIsRemembered()
    {
        var failures = new LastingFailures(atMost: 8);

        for (int name = 0; name < 10_000; name++)
        {
            Assert.True(failures.IsNew($"name-{name}", "refused"));
        }

        Assert.Equal(8, failures.Remembered);
    }

    [Fact]
    public void AFailureNotHeardFromForTheWindowIsForgotten()
    {
        var clock = new ManualTimeProvider(Start);
        var failures = new LastingFailures(atMost: 8, forgottenAfter: TimeSpan.FromMinutes(10), clock);
        failures.IsNew("quiet", "refused");
        failures.IsNew("loud", "refused");

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.False(failures.IsNew("loud", "refused"));
        clock.Advance(TimeSpan.FromMinutes(6));

        Assert.False(failures.IsNew("loud", "refused"));
        Assert.Equal(1, failures.Remembered);
        Assert.False(failures.Passed("quiet"));
        Assert.True(failures.IsNew("quiet", "refused"));
    }
}
