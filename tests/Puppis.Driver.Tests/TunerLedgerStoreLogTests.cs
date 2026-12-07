using System.Text.Json;

using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Tuning;

namespace Puppis.Driver.Tests;

public sealed class TunerLedgerStoreLogTests : IDisposable
{
    private const string Ground = "adapter0.frontend0";
    private const string Sky = "adapter1.frontend0";

    private static readonly TunerDetection Terrestrial = new(
        Ground,
        [DeviceKind.Terrestrial],
        DeviceDetection.Detected,
        null,
        "/dev/dvb/adapter0/frontend0"
    );

    private static readonly TunerDetection Satellite = new(
        Sky,
        [DeviceKind.Satellite],
        DeviceDetection.Detected,
        null,
        "/dev/dvb/adapter1/frontend0"
    );

    private readonly string root = Directory.CreateTempSubdirectory("puppis-ledger-lines-").FullName;
    private readonly string path;
    private readonly DriverConfiguration configuration;
    private readonly CapturingLogger<TunerLedgerStore> log = new();

    public TunerLedgerStoreLogTests()
    {
        path = Path.Combine(root, "driver.json");
        configuration = new DriverConfiguration(
            "/run/carina/driver.sock",
            [new OutputRootSettings("primary", "/srv/recordings")],
            6,
            new TunerSettings(TunerBackend.Dvb, 30, 8 * 1024 * 1024),
            [new DeviceSettings(Ground, DeviceKind.Terrestrial, "/dev/dvb/adapter0/frontend0")]
        );

        File.WriteAllText(path, DriverConfigurationWriter.Serialize(configuration));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    private TunerLedgerStore Store() => new(configuration, path, log);

    private static IReadOnlyList<TunerConfigEntry> Both(bool groundDisabled = false)
        =>
        [
            new TunerConfigEntry { DeviceId = Ground, Disabled = groundDisabled },
            new TunerConfigEntry { DeviceId = Sky },
        ];

    [Fact]
    public void ALedgerSavedWithAChangeLeavesOneLineSayingHowManyTunersItHolds()
    {
        Assert.Equal(LedgerRefusal.None, Store().Save(Both(), [Terrestrial, Satellite]).Refusal);

        CapturedLine saved = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, saved.Level);
        Assert.Equal("The tuner ledger was saved with {Count} tuners.", saved.Template);
        Assert.Equal(2, saved.Values["Count"]);
        Assert.Null(saved.Exception);
    }

    [Fact]
    public void SavingTheLedgerAgainWithNothingChangedLeavesNoSecondLine()
    {
        TunerLedgerStore store = Store();

        store.Save(Both(), [Terrestrial, Satellite]);
        Assert.Equal(LedgerRefusal.None, store.Save(Both(), [Terrestrial, Satellite]).Refusal);

        Assert.Single(log.Entries);

        Assert.Equal(LedgerRefusal.None, store.Save(Both(groundDisabled: true), [Terrestrial, Satellite]).Refusal);

        Assert.Equal(2, log.Saying("The tuner ledger was saved").Count);
    }

    [Fact]
    public void ASavedLedgerThatIsNotThereYetLeavesNoLine()
    {
        File.Delete(path);

        Assert.Null(Store().View().SavedHash);

        Assert.Empty(log.Entries);
    }

    [Fact]
    public void ASavedLedgerThatCannotBeReadIsWrittenOnceWithItsExceptionAndOnceMoreWhenItIsReadAgain()
    {
        TunerLedgerStore store = Store();
        string good = File.ReadAllText(path);
        File.WriteAllText(path, "{ not json at all");

        Assert.Null(store.View().SavedHash);
        Assert.Null(store.View().SavedHash);

        CapturedLine unread = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, unread.Level);
        Assert.StartsWith("The saved tuner ledger at {Path} could not be read,", unread.Template, StringComparison.Ordinal);
        Assert.IsType<JsonException>(unread.Exception, exactMatch: false);
        Assert.Equal(path, unread.Values["Path"]);

        File.WriteAllText(path, good);

        Assert.NotNull(store.View().SavedHash);
        Assert.NotNull(store.View().SavedHash);

        CapturedLine again = Assert.Single(log.Entries.Skip(1));
        Assert.Equal(LogLevel.Information, again.Level);
        Assert.Equal("The saved tuner ledger at {Path} is read again.", again.Template);
        Assert.Null(again.Exception);
        Assert.Equal(path, again.Values["Path"]);
    }

    [Fact]
    public void ALedgerRefusedForWhatItAsksLeavesNoLine()
    {
        LedgerRevision refused = Store().Save([new TunerConfigEntry { DeviceId = "adapter7.frontend0" }], [Terrestrial]);

        Assert.Equal(LedgerRefusal.UnknownDevice, refused.Refusal);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public void ALedgerThatCannotBeWrittenLeavesAWarningCarryingWhatTheFilesystemSaid()
    {
        string unreachable = Path.Combine(root, "nowhere", "driver.json");
        var store = new TunerLedgerStore(configuration, unreachable, log);

        LedgerRevision refused = store.Save(Both(), [Terrestrial, Satellite]);

        Assert.Equal(LedgerRefusal.Unwritable, refused.Refusal);

        CapturedLine line = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal(
            "The tuner ledger could not be written to {Path}; the one already saved is untouched.",
            line.Template
        );
        Assert.Equal(unreachable, line.Values["Path"]);
        Assert.IsAssignableFrom<IOException>(line.Exception);
    }

    [Fact]
    public void ADriverNeverToldWhereItsLedgerLivesRefusesWithoutALineBecauseNothingFailed()
    {
        var store = new TunerLedgerStore(configuration, null, log);

        Assert.Equal(LedgerRefusal.Unwritable, store.Save(Both(), [Terrestrial, Satellite]).Refusal);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public void SwitchingThePowerOfALowNoiseBlockLeavesALineOnlyWhenItChanges()
    {
        TunerLedgerStore store = Store();
        store.Save(Both(), [Terrestrial, Satellite]);

        Assert.Equal(LedgerRefusal.None, store.SwitchLnbPower(Sky, true).Refusal);

        CapturedLine on = Assert.Single(log.Saying("LNB power of"));
        Assert.Equal(LogLevel.Information, on.Level);
        Assert.Equal("LNB power of {DeviceId} was switched {OnOrOff}.", on.Template);
        Assert.Equal(Sky, on.Values["DeviceId"]);
        Assert.Equal("on", on.Values["OnOrOff"]);

        Assert.Equal(LedgerRefusal.None, store.SwitchLnbPower(Sky, true).Refusal);

        Assert.Single(log.Saying("LNB power of"));

        Assert.Equal(LedgerRefusal.None, store.SwitchLnbPower(Sky, false).Refusal);

        Assert.Equal("off", log.Saying("LNB power of")[^1].Values["OnOrOff"]);
        Assert.Single(log.Saying("The tuner ledger was saved"));
    }

    [Fact]
    public void ARefusedSwitchOfThePowerLeavesNoLine()
    {
        Assert.Equal(LedgerRefusal.Malformed, Store().SwitchLnbPower(Ground, true).Refusal);
        Assert.Equal(LedgerRefusal.NotInLedger, Store().SwitchLnbPower("adapter7.frontend0", true).Refusal);
        Assert.Empty(log.Entries);
    }
}
