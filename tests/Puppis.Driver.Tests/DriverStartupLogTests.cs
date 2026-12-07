using System.Text.Json;

using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Dvb;

namespace Puppis.Driver.Tests;

public sealed class DriverStartupLogTests
{
    private readonly CapturingLogger<DriverShutdownBudget> log = new();

    private static DriverConfiguration Configured(TunerBackend backend) =>
        new(
            "/run/carina/driver.sock",
            [new OutputRootSettings("primary", "/srv/recordings")],
            6,
            new TunerSettings(backend),
            [new DeviceSettings("adapter0.frontend0", DeviceKind.Terrestrial, "/dev/dvb/adapter0/frontend0")]
        );

    [Fact]
    public void StartingLeavesOneLineSayingWhichBackendDrivesTheTunersAndHowLongAStopMayTake()
    {
        DriverConfiguration configuration = Configured(TunerBackend.Dvb);
        DriverShutdownBudget budget = DriverShutdownBudget.From(configuration);

        DriverStartup.Announce(configuration, log);

        CapturedLine started = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, started.Level);
        Assert.Null(started.Exception);
        Assert.Equal(TunerBackend.Dvb, started.Values["Backend"]);
        Assert.Equal(budget.TotalSeconds, started.Values["BudgetSeconds"]);
        Assert.Equal(budget.Describe(), started.Values["Budget"]);
    }

    [Fact]
    public void StartingOnTheFakeBackendAlsoLeavesAWarningThatNothingReceivedIsBroadcast()
    {
        DriverStartup.Announce(Configured(TunerBackend.Fake), log);

        Assert.Equal([LogLevel.Information, LogLevel.Warning], log.Entries.Select(entry => entry.Level));
        Assert.StartsWith("tuner.backend is fake:", log.Entries[1].Template, StringComparison.Ordinal);
        Assert.Null(log.Entries[1].Exception);
    }

    [Fact]
    public void ParsingWhatIsNotJsonThrowsSoThatWhoeverReadsItCanCarryTheException()
    {
        Assert.ThrowsAny<JsonException>(() => DriverConfigurationReader.Parse("{ not json at all"));
    }

    [Fact]
    public void ReadingWhatIsNotJsonIsStillAProblemOfTheFile()
    {
        DriverConfigurationResult result = DriverConfigurationReader.Read("{ not json at all");

        Assert.Null(result.Configuration);
        Assert.StartsWith("file: the configuration is not readable JSON:", Assert.Single(result.Problems), StringComparison.Ordinal);
    }
}

public sealed class CarriedFailureTests
{
    [Fact]
    public void ADeviceThatRefusesBecauseOfAnotherFailureCarriesThatFailure()
    {
        var cause = new IOException("synthetic: the transfer was cut short");

        DvbDeviceException refused = DvbFailure.Refused("the tuner did not answer", cause);

        Assert.Same(cause, refused.InnerException);
        Assert.Equal("the tuner did not answer", refused.Message);
        Assert.Equal(DvbFailure.Refused("the tuner did not answer").Failure, refused.Failure);
    }

    [Fact]
    public void TheStagesAFailureCarriesAreReadBackFromItAndFromWhatWrapsIt()
    {
        var failed = new IOException("synthetic: the transfer was cut short");

        Assert.Null(StageTimes.CarriedBy(failed));

        StageTimes.Carry(failed, "started in 12 ms, tuned in 340 ms");

        Assert.Equal("started in 12 ms, tuned in 340 ms", StageTimes.CarriedBy(failed));
        Assert.Equal(
            "started in 12 ms, tuned in 340 ms",
            StageTimes.CarriedBy(DvbFailure.Refused("the tuner did not answer", failed))
        );
        Assert.Null(StageTimes.CarriedBy(new InvalidOperationException("synthetic: nothing was measured")));
    }
}
