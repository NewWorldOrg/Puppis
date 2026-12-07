using System.Text.Json;

using Microsoft.Extensions.Logging;

using Puppis.Contracts;
using Puppis.Driver.Configuration;

namespace Puppis.Driver.Tuning;

public sealed class TunerLedgerStore(
    DriverConfiguration configuration,
    string? path,
    ILogger<TunerLedgerStore>? logger = null
)
{
    private readonly Lock gate = new();

    private readonly Lock reading = new();

    private bool unreadable;

    public string LoadedHash { get; } = TunerLedger.Fingerprint(configuration.Devices);

    public TunerLedgerDto View()
    {
        DriverConfiguration? saved = Saved();

        return new TunerLedgerDto
        {
            Tuners = TunerLedger.Entries(saved?.Devices ?? configuration.Devices),
            LoadedHash = LoadedHash,
            SavedHash = saved is null ? null : TunerLedger.Fingerprint(saved.Devices),
        };
    }

    public LedgerRevision Save(
        IReadOnlyList<TunerConfigEntry>? requested,
        IReadOnlyList<TunerDetection> detected,
        string? expectedSavedHash = null
    )
    {
        lock (gate)
        {
            DriverConfiguration? saved = Saved();

            if (expectedSavedHash is not null
                && !string.Equals(expectedSavedHash, SavedHashOf(saved), StringComparison.Ordinal))
            {
                return LedgerRevision.Refused(
                    LedgerRefusal.Stale,
                    "The ledger has been saved since this one was read; read it again and save from what it says now."
                );
            }

            LedgerRevision revision = TunerLedger.Revise(
                requested,
                detected,
                saved?.Devices ?? configuration.Devices
            );

            if (!revision.TryGetDevices(out IReadOnlyList<DeviceSettings>? devices))
            {
                return revision;
            }

            LedgerRevision written = Write(saved, devices, revision);

            if (written.Refusal is LedgerRefusal.None
                && !string.Equals(SavedHashOf(saved), TunerLedger.Fingerprint(devices), StringComparison.Ordinal))
            {
                logger?.LogInformation("The tuner ledger was saved with {Count} tuners.", devices.Count);
            }

            return written;
        }
    }

    public LedgerRevision SwitchLnbPower(string deviceId, bool on)
    {
        lock (gate)
        {
            DriverConfiguration? saved = Saved();
            IReadOnlyList<DeviceSettings> current = saved?.Devices ?? configuration.Devices ?? [];

            if (current.FirstOrDefault(device => string.Equals(device?.Id, deviceId, StringComparison.Ordinal))
                is not { } named)
            {
                return LedgerRevision.Refused(
                    LedgerRefusal.NotInLedger,
                    $"The ledger holds no tuner called '{deviceId}'."
                );
            }

            if (on && named.Kind is not DeviceKind.Satellite)
            {
                return LedgerRevision.Refused(
                    LedgerRefusal.Malformed,
                    $"'{deviceId}' is not a satellite tuner, and only a satellite tuner powers a low-noise block."
                );
            }

            IReadOnlyList<DeviceSettings> devices =
            [
                .. current.Select(device => ReferenceEquals(device, named) ? device with { LnbPower = on } : device),
            ];

            LedgerRevision written = Write(saved, devices, LedgerRevision.Accepted(devices));

            if (written.Refusal is LedgerRefusal.None && named.LnbPower != on)
            {
                logger?.LogInformation(
                    "LNB power of {DeviceId} was switched {OnOrOff}.",
                    deviceId,
                    on ? "on" : "off"
                );
            }

            return written;
        }
    }

    private static string? SavedHashOf(DriverConfiguration? saved)
        => saved is null ? null : TunerLedger.Fingerprint(saved.Devices);

    private LedgerRevision Write(
        DriverConfiguration? saved,
        IReadOnlyList<DeviceSettings> devices,
        LedgerRevision revision
    )
    {
        IReadOnlyList<string> problems = DriverConfigurationReader.DeviceProblems(
            devices,
            configuration.Tuner?.Backend ?? TunerBackend.Unspecified
        );

        if (problems.Count > 0)
        {
            return LedgerRevision.Refused(
                LedgerRefusal.Malformed,
                WithoutDeviceNodes(
                    $"This ledger would leave the driver unable to start: {string.Join(" ", problems)}",
                    devices
                )
            );
        }

        if (path is null)
        {
            return LedgerRevision.Refused(
                LedgerRefusal.Unwritable,
                "This driver was never told where its ledger is kept, so it has nowhere to save one."
            );
        }

        string json = DriverConfigurationWriter.Serialize(
            (saved ?? configuration) with
            {
                Devices = devices,
            }
        );

        try
        {
            AtomicFile.Replace(path, json);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(
                error,
                "The tuner ledger could not be written to {Path}; the one already saved is untouched.",
                path
            );

            return LedgerRevision.Refused(
                LedgerRefusal.Unwritable,
                "The ledger could not be written where this driver keeps it; the one already saved is untouched."
            );
        }

        return revision;
    }

    private static string WithoutDeviceNodes(
        string detail,
        IReadOnlyList<DeviceSettings> devices
    )
    {
        foreach (DeviceSettings device in devices)
        {
            if (device.DevicePath is { Length: > 0 } node && device.Id is { } deviceId)
            {
                detail = detail.Replace(node, deviceId, StringComparison.Ordinal);
            }
        }

        return detail;
    }

    private DriverConfiguration? Saved()
    {
        if (path is null)
        {
            return null;
        }

        DriverConfiguration? saved;

        try
        {
            saved = DriverConfigurationReader.Parse(File.ReadAllText(path));
        }
        catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            SayTheSavedLedgerCannotBeRead(error);

            return null;
        }

        SayTheSavedLedgerIsReadAgain();

        return saved;
    }

    private void SayTheSavedLedgerCannotBeRead(Exception error)
    {
        lock (reading)
        {
            if (unreadable)
            {
                return;
            }

            unreadable = true;
        }

        logger?.LogWarning(
            error,
            "The saved tuner ledger at {Path} could not be read, so the ledger loaded at startup is used and the next save writes over what is there; this is not written again until it has been read.",
            path
        );
    }

    private void SayTheSavedLedgerIsReadAgain()
    {
        lock (reading)
        {
            if (!unreadable)
            {
                return;
            }

            unreadable = false;
        }

        logger?.LogInformation("The saved tuner ledger at {Path} is read again.", path);
    }
}
