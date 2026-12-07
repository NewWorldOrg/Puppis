using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Puppis.Driver.Configuration;
using Puppis.Driver.Logs;

namespace Puppis.Driver.Tuning;

public sealed class TunerPatrol(
    DriverConfiguration configuration,
    TunerHardwareBook book,
    ITunerPresence presence,
    Func<IEnumerable<string>> heldDevices,
    TimeProvider clock,
    ILogger<TunerPatrol>? logger = null,
    Action<DeviceSettings, bool>? looked = null
) : IHostedService, IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private readonly LastingFailures unseen = new();

    private readonly LastingFailures unfollowed = new();

    private ITimer? timer;

    public void Walk()
    {
        HashSet<string> held = new(heldDevices(), StringComparer.Ordinal);

        foreach (DeviceSettings device in configuration.Devices ?? [])
        {
            if (device?.Id is not { } deviceId || held.Contains(deviceId))
            {
                continue;
            }

            LookAtOne(device);
        }
    }

    private void LookAtOne(DeviceSettings device) =>
        TimerBoundary.Run(
            () =>
            {
                if (LookAt(device) is not null)
                {
                    SayWhatFollowsPasses(device);
                }
            },
            failed => SayWhatFollowsFailed(device, failed)
        );

    private void SayWhatFollowsFailed(DeviceSettings device, Exception failed)
    {
        if (!unfollowed.IsNew(device.Id ?? string.Empty, failed))
        {
            (logger ?? NullLogger<TunerPatrol>.Instance).LogDebug(
                "Looking for the tuner {DeviceId} failed part way again, in the way already written.",
                device.Id
            );

            return;
        }

        (logger ?? NullLogger<TunerPatrol>.Instance).LogError(
            failed,
            "Looking for the tuner {DeviceId} failed part way, so what follows from whether it is plugged in may not have been done; the other tuners are still looked for, and it is looked for again every {Interval}, without another line until the failure changes or a look passes.",
            device.Id,
            Interval
        );
    }

    private void SayWhatFollowsPasses(DeviceSettings device)
    {
        if (unfollowed.Passed(device.Id ?? string.Empty))
        {
            (logger ?? NullLogger<TunerPatrol>.Instance).LogInformation("Looking for the tuner {DeviceId} passes again.", device.Id);
        }
    }

    private void SayItCouldNotBeLookedFor(DeviceSettings device, Exception error)
    {
        if (!unseen.IsNew(device.Id ?? string.Empty, error))
        {
            (logger ?? NullLogger<TunerPatrol>.Instance).LogDebug(
                "The tuner {DeviceId} could still not be looked for, in the way already written.",
                device.Id
            );

            return;
        }

        (logger ?? NullLogger<TunerPatrol>.Instance).LogWarning(
            error,
            "The tuner {DeviceId} could not be looked for; it is looked for again every {Interval}, without another line until the failure changes or it can be looked for.",
            device.Id,
            Interval
        );
    }

    public bool? LookAt(DeviceSettings device)
    {
        bool present;

        try
        {
            present = presence.IsPresent(device, book.For(device));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SayItCouldNotBeLookedFor(device, error);

            return null;
        }

        bool again = unseen.Passed(device.Id ?? string.Empty);

        try
        {
            book.Looked(device, present);
            looked?.Invoke(device, present);
        }
        finally
        {
            if (again)
            {
                (logger ?? NullLogger<TunerPatrol>.Instance).LogInformation("The tuner {DeviceId} can be looked for again.", device.Id);
            }
        }

        return present;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        timer = clock.CreateTimer(
            TimerBoundary.Around(
                Walk,
                failed => (logger ?? NullLogger<TunerPatrol>.Instance).LogError(
                    failed,
                    "Looking for the idle tuners failed, and the next look is in {Interval}",
                    Interval
                )
            ),
            null,
            TimeSpan.Zero,
            Interval
        );

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        return Task.CompletedTask;
    }

    public void Dispose() => timer?.Dispose();
}
