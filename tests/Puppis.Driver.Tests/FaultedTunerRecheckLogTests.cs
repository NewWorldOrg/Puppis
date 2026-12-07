using Microsoft.Extensions.Logging;

using Puppis.Driver.Configuration;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class FaultedTunerRecheckLogTests
{
    private static readonly DateTimeOffset Start = new(2026, 8, 13, 21, 0, 0, TimeSpan.Zero);

    private static readonly DeviceSettings Tuner = new("adapter0", DeviceKind.Terrestrial);

    private readonly SteppedTimeProvider clock = new(Start);

    private readonly CapturingLogger<FaultedTunerRecheck> log = new();

    private sealed class OpensOnceTold : ITunerDeviceCheck
    {
        public Exception? Refusal { get; set; }

        public int Tried { get; private set; }

        public void Check(DeviceSettings device)
        {
            Tried++;

            if (Refusal is { } refusal)
            {
                throw refusal;
            }
        }
    }

    [Fact]
    public void ATryThatStillCannotOpenTheDeviceCarriesTheExceptionOnItsWarning()
    {
        var refusal = new IOException("the transport stream reader would not open");
        var check = new OpensOnceTold { Refusal = refusal };
        using var recheck = new FaultedTunerRecheck(check, clock, log);
        recheck.Schedule(Tuner, _ => { });

        clock.Advance(FaultedTunerRecheck.Intervals[0]);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Same(refusal, line.Exception);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(recheck.NextTryOf("adapter0"), line.Values["NextTryAt"]);
        Assert.False(line.Values.ContainsKey("Reason"));
        Assert.DoesNotContain(refusal.Message, line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATryThatBreaksBeforeTheDeviceIsOpenedIsWrittenAsAnErrorAndTheDeviceIsTriedAgainLater()
    {
        var broken = new InvalidOperationException("the table of tuners could not be read");
        var check = new OpensOnceTold();
        bool breaks = true;
        using var recheck = new FaultedTunerRecheck(check, clock, log, _ => breaks ? throw broken : true);
        List<string> handedBack = [];
        recheck.Schedule(Tuner, handedBack.Add);

        clock.Advance(FaultedTunerRecheck.Intervals[0]);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(broken, line.Exception);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Equal(clock.GetUtcNow() + FaultedTunerRecheck.Intervals[1], line.Values["NextTryAt"]);
        Assert.Equal(line.Values["NextTryAt"], recheck.NextTryOf("adapter0"));
        Assert.Equal(0, check.Tried);

        breaks = false;
        clock.Advance(FaultedTunerRecheck.Intervals[1]);

        Assert.Equal(1, check.Tried);
        Assert.Equal(["adapter0"], handedBack);
        Assert.Single(log.Entries);
    }

    [Fact]
    public void ADeviceThatOpenedAndCouldNotBeHandedBackOutIsWrittenAsAnErrorThatSaysItIsNotTriedAgain()
    {
        var broken = new InvalidOperationException("the tuner could not be handed back out");
        var check = new OpensOnceTold();
        using var recheck = new FaultedTunerRecheck(check, clock, log);
        recheck.Schedule(Tuner, _ => throw broken);

        clock.Advance(FaultedTunerRecheck.Intervals[0]);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Same(broken, line.Exception);
        Assert.Equal("adapter0", line.Values["DeviceId"]);
        Assert.Contains("is not tried again", line.Message, StringComparison.Ordinal);
        Assert.Null(recheck.NextTryOf("adapter0"));
        Assert.Equal(1, check.Tried);
    }

    [Fact]
    public void ADeviceThatOpensWhenTriedAgainLeavesNoLineHere()
    {
        var check = new OpensOnceTold();
        using var recheck = new FaultedTunerRecheck(check, clock, log);
        recheck.Schedule(Tuner, _ => { });

        clock.Advance(FaultedTunerRecheck.Intervals[0]);

        Assert.Empty(log.Entries);
    }
}
