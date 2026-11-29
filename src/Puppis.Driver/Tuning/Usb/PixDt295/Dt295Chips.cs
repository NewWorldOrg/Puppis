using Puppis.Driver.Tuning.Usb.Bridge;

namespace Puppis.Driver.Tuning.Usb.PixDt295;

public sealed class Dt295Chips(BridgeI2c i2c)
{
    public const byte Terrestrial = 0x10 << 1;

    public const byte Satellite = 0x11 << 1;

    public const byte Gateway = 0xFE;

    public const byte TunerWrite = 0xC0;

    public const byte TunerRead = 0xC1;

    public const byte TunerReadPointer = 0xFB;

    public const byte TunerBank = 0x00;

    public const byte DemodulatorReadBack = 0x0E;

    public const byte TunerReadBack = 0x10;

    public static readonly IReadOnlySet<byte> HeldDemodulatorRegisters = new HashSet<byte>([0x03, 0x0E, 0x0F, 0x25]);

    public static readonly IReadOnlySet<byte> HeldTunerRegisters = new HashSet<byte>(
        [0x0B, 0x0D, 0x0F, 0x10, 0x11, 0x12, 0x14, 0x6E, 0x7C]
    );

    private readonly Dictionary<byte, byte> demodulator = [];
    private readonly Dictionary<byte, byte> tuner = [];
    private bool skipping = true;
    private bool holding = true;
    private bool tunerOnItsFirstBank = true;

    public bool HoldsAnything => demodulator.Count > 0 || tuner.Count > 0;

    public void WriteT(byte register, params ReadOnlySpan<byte> values)
    {
        if (values.Length is not 1)
        {
            ForgetFrom(demodulator, register, values.Length);
            i2c.Write(Terrestrial, [register, .. values]);

            return;
        }

        byte value = values[0];

        if (Unchanged(demodulator, skipping && holding, register, value))
        {
            return;
        }

        demodulator.Remove(register);
        i2c.Write(Terrestrial, [register, value]);
        Hold(demodulator, HeldDemodulatorRegisters, holding, register, value);
    }

    public byte[] ReadT(byte register, int count) => Read(Terrestrial, [register], count);

    public void ModifyT(byte register, byte keep, byte set)
    {
        byte current = demodulator.TryGetValue(register, out byte held) && holding ? held : ReadT(register, 1)[0];
        WriteT(register, (byte)((current & keep) | set));
    }

    public void WriteS(byte register, params ReadOnlySpan<byte> values) => i2c.Write(Satellite, [register, .. values]);

    public byte[] ReadS(byte register, int count) => Read(Satellite, [register], count);

    public void WriteRT(byte register, params ReadOnlySpan<byte> values)
    {
        bool holdingThisBank = holding && tunerOnItsFirstBank;

        if (values.Length is not 1)
        {
            ForgetFrom(tuner, register, values.Length);
            i2c.Write(Terrestrial, [Gateway, TunerWrite, register, .. values]);

            return;
        }

        byte value = values[0];

        if (Unchanged(tuner, skipping && holdingThisBank, register, value))
        {
            return;
        }

        tuner.Remove(register);
        i2c.Write(Terrestrial, [Gateway, TunerWrite, register, value]);
        Hold(tuner, HeldTunerRegisters, holdingThisBank, register, value);

        if (register is TunerBank)
        {
            tunerOnItsFirstBank = value is 0;
        }
    }

    public byte ReadRT(byte register)
    {
        i2c.Write(Terrestrial, [Gateway, TunerWrite, TunerReadPointer, register]);

        return Read(Terrestrial, [Gateway, TunerRead], 1)[0];
    }

    public void ModifyRT(byte register, byte keep, byte set)
    {
        bool known = holding && tunerOnItsFirstBank && tuner.ContainsKey(register);
        byte current = known ? tuner[register] : ReadRT(register);
        WriteRT(register, (byte)((current & keep) | set));
    }

    public void WriteRS(byte register, params ReadOnlySpan<byte> values) =>
        i2c.Write(Satellite, [Gateway, TunerWrite, register, .. values]);

    public byte[] ReadRS(int count) => Read(Satellite, [Gateway, TunerRead], count);

    public void Forget()
    {
        demodulator.Clear();
        tuner.Clear();
    }

    public void SendingEveryWrite(Action writes)
    {
        skipping = false;

        try
        {
            writes();
        }
        finally
        {
            skipping = true;
        }
    }

    public void SendingWithoutHolding(Action writes)
    {
        holding = false;
        Forget();

        try
        {
            SendingEveryWrite(writes);
        }
        finally
        {
            Forget();
            holding = true;
        }
    }

    public bool ReadsAsHeld()
    {
        bool asHeld =
            tunerOnItsFirstBank
            && (!demodulator.TryGetValue(DemodulatorReadBack, out byte demodulatorHeld) || ReadT(DemodulatorReadBack, 1)[0] == demodulatorHeld)
            && (!tuner.TryGetValue(TunerReadBack, out byte tunerHeld) || ReadRT(TunerReadBack) == tunerHeld);

        if (!asHeld)
        {
            Forget();
        }

        return asHeld;
    }

    private static bool Unchanged(Dictionary<byte, byte> held, bool holding, byte register, byte value) =>
        holding && held.TryGetValue(register, out byte last) && last == value;

    private static void Hold(Dictionary<byte, byte> held, IReadOnlySet<byte> eligible, bool holding, byte register, byte value)
    {
        if (holding && eligible.Contains(register))
        {
            held[register] = value;
        }
    }

    private static void ForgetFrom(Dictionary<byte, byte> held, byte register, int count)
    {
        for (int at = 0; at < Math.Max(count, 1); at++)
        {
            held.Remove((byte)(register + at));
        }
    }

    private byte[] Read(byte address, ReadOnlySpan<byte> written, int count)
    {
        byte[] into = new byte[count];
        i2c.WriteThenRead(address, written, into);

        return into;
    }
}
