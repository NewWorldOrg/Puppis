using Puppis.Contracts;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Usb;
using Puppis.Driver.Tuning.Usb.PixDt295;

namespace Puppis.Driver.Tests;

public sealed class Dt295HeldRegistersTests
{
    private const string Channel27 = """
        RT 0B 01
        RT 12 01
        wait 20
        T 03 00
        T 1D AA
        T 1E AA
        T 1F AA
        T 25 00
        T 23 4D
        RTM 0D 00
        RT 0F 20
        RT 10 49
        RT 11 8B
        RT 00 01
        RT 31 81
        RT 00 00
        RT 7C 1F
        RT 12 00
        RTM 6E 80
        RTM 14 00
        RT 12 01
        wait 20
        RT 6E 00
        TM 0E 71
        T 0F 10
        T 01 40
        T 23 4C
        wait 100
        T 1D 02
        T 1E 2A
        T 1F 8A
        wait 10
        TR 80
        TR B0
        """;

    private const string Channel22AfterChannel27 = """
        TR 0E
        RTR 10
        RT 0B 01
        RT 12 01
        wait 20
        T 03 00
        T 1D AA
        T 1E AA
        T 1F AA
        T 23 4D
        RT 10 C9
        RT 11 83
        RT 00 01
        RT 31 81
        RT 00 00
        RT 12 00
        RT 6E 80
        RT 12 01
        wait 20
        RT 6E 00
        T 01 40
        T 23 4C
        wait 100
        T 1D 02
        T 1E 2A
        T 1F 8A
        wait 10
        TR 80
        TR B0
        """;

    private static (Dt295Chips Chips, FakeDt295 Device) Chips()
    {
        FakeDt295 device = FakeDt295.Locking();

        return (PixDt295Support.Chips(device), device);
    }

    private static (Dt295Frontend Frontend, FakeDt295 Device) Frontend()
    {
        FakeDt295 device = FakeDt295.Locking();
        (DevicePacing pacing, _) = PixDt295Support.Pacing(device);

        return (new Dt295Frontend(PixDt295Support.Chips(device), pacing), device);
    }

    private static Dt295Frontend TunedAndRested(FakeDt295 device, Dt295Frontend frontend, int channel = 27)
    {
        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(channel));
        frontend.LeaveTheTerrestrialSide();
        device.Log.Clear();

        return frontend;
    }

    [Fact]
    public void AValueAlreadyWrittenToAHeldRegisterIsNotWrittenAgain()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();

        chips.WriteRT(0x0F, 0x20);
        chips.WriteRT(0x0F, 0x20);
        chips.WriteT(0x0F, 0x10);
        chips.WriteT(0x0F, 0x10);
        chips.WriteRT(0x0F, 0x21);

        Assert.Equal(PixDt295Support.Expected("RT 0F 20\nT 0F 10\nRT 0F 21"), PixDt295Support.Written(device));
    }

    [Fact]
    public void ARegisterThatIsNotHeldIsWrittenEveryTime()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();

        chips.WriteT(0x01, 0x40);
        chips.WriteT(0x01, 0x40);
        chips.WriteRT(0x31, 0x81);
        chips.WriteRT(0x31, 0x81);

        Assert.Equal(PixDt295Support.Expected("T 01 40\nT 01 40\nRT 31 81\nRT 31 81"), PixDt295Support.Written(device));
    }

    [Fact]
    public void NothingIsHeldOrSkippedWhileTheTunersOtherBankIsSelected()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();

        chips.WriteRT(0x10, 0x49);
        chips.WriteRT(0x00, 0x01);
        chips.WriteRT(0x10, 0x49);
        chips.WriteRT(0x00, 0x00);
        chips.WriteRT(0x10, 0x49);
        chips.WriteRT(0x10, 0x49);

        Assert.Equal(
            PixDt295Support.Expected("RT 10 49\nRT 00 01\nRT 10 49\nRT 00 00\nRT 10 49"),
            PixDt295Support.Written(device)
        );
    }

    [Fact]
    public void AHeldRegisterIsChangedFromWhatWasHeldWithoutReadingItAgain()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();

        chips.WriteRT(0x6E, 0x01);
        chips.ModifyRT(0x6E, 0xFF, 0x80);
        chips.WriteT(0x0E, 0x71);
        chips.ModifyT(0x0E, 0x70, 0x01);

        Assert.Equal(PixDt295Support.Expected("RT 6E 01\nRT 6E 81\nT 0E 71"), PixDt295Support.Written(device));
    }

    [Fact]
    public void ARegisterNotYetHeldIsReadBeforeItIsChanged()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();
        device.TerrestrialTuner[0x14] = 0x33;

        chips.ModifyRT(0x14, 0xDF, 0x00);
        chips.ModifyRT(0x14, 0xDF, 0x00);

        Assert.Equal(PixDt295Support.Expected("RTM 14 13"), PixDt295Support.Written(device));
    }

    [Fact]
    public void ForgettingSendsEveryWriteAgain()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();
        chips.WriteRT(0x0F, 0x20);

        chips.Forget();
        chips.WriteRT(0x0F, 0x20);

        Assert.Equal(PixDt295Support.Expected("RT 0F 20\nRT 0F 20"), PixDt295Support.Written(device));
    }

    [Fact]
    public void WritesSentWithoutHoldingAreAllSentAndLeaveNothingHeld()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();
        chips.WriteRT(0x0B, 0x01);

        chips.SendingWithoutHolding(() =>
        {
            chips.WriteRT(0x0B, 0x01);
            chips.WriteRT(0x0B, 0x01);
        });

        Assert.False(chips.HoldsAnything);
        Assert.Equal(PixDt295Support.Expected("RT 0B 01\nRT 0B 01\nRT 0B 01"), PixDt295Support.Written(device));
    }

    [Fact]
    public void WritesAskedToBeSentAreSentAndStillHeld()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();
        chips.WriteT(0x25, 0x00);

        chips.SendingEveryWrite(() => chips.WriteT(0x25, 0x00));
        chips.WriteT(0x25, 0x00);

        Assert.Equal(PixDt295Support.Expected("T 25 00\nT 25 00"), PixDt295Support.Written(device));
    }

    [Fact]
    public void AChipThatNoLongerReadsAsHeldIsForgotten()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();
        chips.WriteT(0x0E, 0x71);
        chips.WriteRT(0x10, 0x49);
        device.TerrestrialTuner[0x10] = 0x00;

        Assert.False(chips.ReadsAsHeld());
        Assert.False(chips.HoldsAnything);
    }

    [Fact]
    public void AChipThatReadsAsHeldKeepsWhatIsHeld()
    {
        (Dt295Chips chips, FakeDt295 device) = Chips();
        chips.WriteT(0x0E, 0x71);
        chips.WriteRT(0x10, 0x49);
        device.Log.Clear();

        Assert.True(chips.ReadsAsHeld());
        Assert.True(chips.HoldsAnything);
        Assert.Equal(PixDt295Support.Expected("TR 0E\nRTR 10"), PixDt295Support.Written(device));
    }

    [Fact]
    public void TheFirstTuneWritesTheWholeTable()
    {
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();

        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27));

        Assert.Equal(PixDt295Support.Expected(Channel27), PixDt295Support.Written(device));
    }

    [Fact]
    public void ATuneAfterRestWritesOnlyWhatDiffersFromWhatTheChipsHold()
    {
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();
        TunedAndRested(device, frontend);

        bool locked = frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(22));

        Assert.True(locked);
        Assert.Equal(PixDt295Support.Expected(Channel22AfterChannel27), PixDt295Support.Written(device));
    }

    [Fact]
    public void ATuneAfterRestSendsFewerRequestsThanTheFirst()
    {
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();
        long before = device.Requests;
        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27));
        long first = device.Requests - before;
        frontend.LeaveTheTerrestrialSide();
        before = device.Requests;

        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27));

        Assert.True(device.Requests - before < first * 3 / 4, $"{device.Requests - before} requests after {first}");
    }

    [Fact]
    public void TheRestIsWrittenInFullEvenWhereTheValuesAreHeld()
    {
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();
        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27));
        device.Log.Clear();

        frontend.LeaveTheTerrestrialSide();

        Assert.Equal(PixDt295Support.Expected("T 25 00\nT 23 4D\nT 03 90\nRT 12 00\nRT 0B 00"), PixDt295Support.Written(device));
    }

    [Fact]
    public void AResetDemodulatorHasTheWholeTableWrittenAgain()
    {
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();
        TunedAndRested(device, frontend);
        device.Demodulator[0x0E] = Dt295Frontend.DemodulatorIdentity;

        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27));

        Assert.Equal([.. PixDt295Support.Expected("TR 0E"), .. PixDt295Support.Expected(Channel27)], PixDt295Support.Written(device));
    }

    [Fact]
    public void ATunerThatLostItsFrequencyHasTheWholeTableWrittenAgain()
    {
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();
        TunedAndRested(device, frontend);
        device.TerrestrialTuner[0x10] = 0x00;

        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27));

        Assert.Equal(
            [.. PixDt295Support.Expected("TR 0E\nRTR 10"), .. PixDt295Support.Expected(Channel27)],
            PixDt295Support.Written(device)
        );
    }

    [Fact]
    public void ATuneThatFailsPartWayLeavesNothingHeld()
    {
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();
        TunedAndRested(device, frontend);
        device.Acknowledging = false;

        Assert.ThrowsAny<Exception>(() => frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27)));
        device.Acknowledging = true;
        device.Log.Clear();
        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27));

        Assert.Equal(PixDt295Support.Expected(Channel27), PixDt295Support.Written(device));
    }

    [Fact]
    public void InitialisingTheChipsAgainLeavesNothingHeld()
    {
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();
        TunedAndRested(device, frontend);

        frontend.Initialise();
        device.Log.Clear();
        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27));

        Assert.Equal(
            PixDt295Support.Expected(
                Channel27.Replace("RTM 6E 80", "RTM 6E 81").Replace("RT 6E 00", "RT 6E 01").Replace("RTM 14 00", "RTM 14 13")
            ),
            PixDt295Support.Written(device)
        );
    }

    [Fact]
    public void TheInitialisationTableIsWrittenInFullAfterATune()
    {
        (Dt295Frontend fresh, FakeDt295 freshDevice) = Frontend();
        fresh.Initialise();
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();
        TunedAndRested(device, frontend);
        device.TerrestrialTuner[0x31] = 0x00;

        frontend.Initialise();

        Assert.Equal(PixDt295Support.Written(freshDevice), PixDt295Support.Written(device));
    }

    [Fact]
    public void ComingBackFromTheSatelliteSideWritesTheWholeTable()
    {
        (Dt295Frontend frontend, FakeDt295 device) = Frontend();
        device.Satellite[0xE6] = 0x40;
        device.Satellite[0xE7] = 0x10;
        TunedAndRested(device, frontend);
        frontend.TuneSatellite(BroadcastStandards.BsCentreKHz(1), 0x4010, "/dev/x");
        device.Log.Clear();

        frontend.TuneTerrestrial(BroadcastStandards.TerrestrialCentreHz(27));

        Assert.Equal(PixDt295Support.Expected(Channel27), PixDt295Support.Written(device).Skip(14));
    }
}
