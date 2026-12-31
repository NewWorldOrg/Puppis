using System.Diagnostics.CodeAnalysis;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Puppis.Contracts;
using Puppis.Driver.CardLending;
using Puppis.Driver.Configuration;
using Puppis.Driver.Descrambling;
using Puppis.Driver.Diagnostics;
using Puppis.Driver.Disks;
using Puppis.Driver.Events;
using Puppis.Driver.Ipc;
using Puppis.Driver.Logs;
using Puppis.Driver.Reception;
using Puppis.Driver.Recording;
using Puppis.Driver.Sessions;
using Puppis.Driver.Tuning;
using Puppis.Driver.Tuning.Usb.PixDt295;

namespace Puppis.Driver;

public enum DriverHostRefusal
{
    None,

    Configuration,

    Socket,
}

public sealed record DriverHostResult
{
    private DriverHostResult(
        IHost? host,
        DriverHostRefusal refusal,
        IReadOnlyList<string> problems
    )
    {
        Host = host;
        Refusal = refusal;
        Problems = problems;
    }

    public IHost? Host { get; }

    public DriverHostRefusal Refusal { get; }

    public IReadOnlyList<string> Problems { get; }

    public static DriverHostResult Serving(IHost host) =>
        new(host, DriverHostRefusal.None, []);

    public static DriverHostResult Refused(
        DriverHostRefusal refusal,
        IReadOnlyList<string> problems
    ) => new(null, refusal, problems);

    public bool TryGetHost([NotNullWhen(true)] out IHost? host)
    {
        host = Host;

        return host is not null;
    }
}

public static class DriverHost
{
    public static async Task<int> RunAsync(
        IHost host,
        DriverConfiguration configuration,
        DriverStopRequest stopRequest,
        TextWriter error
    )
    {
        using (host)
        {
            ILoggerFactory loggers = host.Services.GetRequiredService<ILoggerFactory>();
            using ProcessBoundary boundary = ProcessBoundary.Watch(loggers);

            DriverStartup.Announce(configuration, loggers.CreateLogger(typeof(DriverStartup)));

            try
            {
                await host.RunAsync();
            }
            catch (Exception failed)
            {
                boundary.HostFailed(failed);

                return DriverStartup.ReportFailure(failed, error);
            }
        }

        return DriverStartup.ExitCodeFor(stopRequest.WasAsked);
    }

    public static DriverHostResult Create(
        string[] args,
        DriverConfiguration configuration,
        Action<IServiceCollection>? reshapeServices = null,
        string? configurationPath = null,
        DriverStopRequest? stopRequest = null,
        string? stateDirectory = null
    )
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(args);

        IReadOnlyList<string> wouldBindTcp = TcpBindingGate.Inspect(builder.Configuration, args);
        if (wouldBindTcp.Count > 0)
        {
            return DriverHostResult.Refused(DriverHostRefusal.Configuration, wouldBindTcp);
        }

        List<string> lendingProblems = [];
        LendingPlan? lending = CardLendingRules.Plan(configuration.CardLending?.Lend, lendingProblems);
        CardLoan? loan = CardLendingRules.Loan(configuration.CardLending?.Borrow, lendingProblems);
        if (lendingProblems.Count > 0)
        {
            return DriverHostResult.Refused(DriverHostRefusal.Configuration, lendingProblems);
        }

        string socketPath = configuration.SocketPath!;

        try
        {
            DriverSocket.ClearStale(socketPath);
        }
        catch (DriverSocketException error)
        {
            return DriverHostResult.Refused(DriverHostRefusal.Socket, [error.Message]);
        }

        builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, string.Empty);
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.ListenUnixSocket(socketPath);
        });

        builder
            .Services.AddOptions<HostOptions>()
            .Configure<TunerSessionManager>(
                (options, manager) =>
                    options.ShutdownTimeout =
                        manager.ShutdownBudget + DriverShutdownBudget.DefaultHostSlack
            );
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, DriverJson.Context)
        );

        builder.Services.AddSingleton(configuration);
        builder.Services.AddSingleton(stopRequest ?? new DriverStopRequest());
        builder.Services.RemoveAll<IHostLifetime>();
        builder.Services.AddSingleton<IHostLifetime, DriverSignalLifetime>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(provider => new DriverLogBook(
            provider.GetRequiredService<TimeProvider>(),
            Guid.NewGuid().ToString("N"),
            stateDirectory
        ));
        DriverLogging.Apply(builder.Logging);
        builder.Services.AddSingleton(provider =>
            Descramblers.For(
                provider.GetRequiredService<DriverConfiguration>(),
                loan,
                provider.GetRequiredService<ILogger<Descramblers>>(),
                provider.GetRequiredService<TimeProvider>(),
                SlotCards.For(
                    provider.GetRequiredService<DriverConfiguration>(),
                    loan is not null,
                    provider.GetRequiredService<ILogger<Descramblers>>(),
                    provider.GetRequiredService<TimeProvider>()
                )
            )
        );

        if (lending is not null)
        {
            builder.Services.AddSingleton(provider =>
            {
                ILogger<CardLendingServer> logger = provider.GetRequiredService<ILogger<CardLendingServer>>();

                return new CardLendingServer(
                    lending,
                    Descramblers.CardsToLend(logger),
                    provider.GetRequiredService<TimeProvider>(),
                    logger,
                    provider.GetRequiredService<DriverLogBook>()
                );
            });
            builder.Services.AddHostedService(provider => provider.GetRequiredService<CardLendingServer>());
        }
        builder.Services.AddSingleton(provider =>
            DriverGreeting.ForThisProcess(
                provider.GetRequiredService<IDescramblerFactory>().Unscrambles,
                configuration.Name,
                provider.GetRequiredService<TimeProvider>().GetUtcNow(),
                provider.GetRequiredService<DriverLogBook>().BootId
            )
        );
        builder.Services.AddSingleton(provider => new TunerDeviceFactory(
            provider.GetRequiredService<DriverConfiguration>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IDescramblerFactory>(),
            provider.GetRequiredService<ILogger<TunerDeviceFactory>>()
        ));
        builder.Services.AddSingleton<ITunerDeviceFactory>(provider =>
            provider.GetRequiredService<TunerDeviceFactory>()
        );
        builder.Services.AddSingleton<ITunerDeviceCheck>(provider =>
            provider.GetRequiredService<TunerDeviceFactory>()
        );
        builder.Services.AddSingleton(_ => TunerDetectors.For(configuration));
        builder.Services.AddSingleton(provider =>
            new TunerHardwareBook(configuration, provider.GetRequiredService<TimeProvider>())
        );
        builder.Services.AddSingleton(provider => new TunerLedgerStore(
            configuration,
            configurationPath,
            provider.GetRequiredService<ILogger<TunerLedgerStore>>()
        ));
        builder.Services.AddSingleton<IRecordingWriterFactory, RecordingWriterFactory>();
        builder.Services.AddSingleton<DriverEventHub>();
        builder.Services.AddSingleton(provider => new DiagnosticsStore(
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<DriverEventHub>()
        ));
        builder.Services.AddSingleton(provider =>
        {
            var store = new ReceptionStore(
                new ReceptionBook(),
                stateDirectory,
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<ReceptionStore>>()
            );

            store.Load([.. (configuration.Devices ?? []).Select(device => device?.Id).OfType<string>()]);

            return store;
        });
        builder.Services.AddSingleton(provider => provider.GetRequiredService<ReceptionStore>().Book);
        builder.Services.AddSingleton<IReceptionProbeFactory>(provider =>
            provider.GetRequiredService<TunerDeviceFactory>()
        );
        builder.Services.TryAddSingleton<IMountTable, ProcMountTable>();
        builder.Services.TryAddSingleton<IDiskRoom, DiskRoom>();
        builder.Services.AddSingleton(provider => new RecordingDisks(
            provider.GetRequiredService<DriverConfiguration>(),
            provider.GetRequiredService<IMountTable>(),
            provider.GetRequiredService<ILogger<RecordingDisks>>(),
            provider.GetRequiredService<IDiskRoom>(),
            provider.GetRequiredService<TimeProvider>()
        ));
        builder.Services.AddSingleton(provider => new TunerSessionManager(
            provider.GetRequiredService<DriverConfiguration>(),
            provider.GetRequiredService<ITunerDeviceFactory>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<TunerSessionManager>>(),
            events: provider.GetRequiredService<DriverEventHub>(),
            diagnostics: provider.GetRequiredService<DiagnosticsStore>(),
            recordingWriters: provider.GetRequiredService<IRecordingWriterFactory>(),
            deviceCheck: provider.GetRequiredService<ITunerDeviceCheck>(),
            presence: device => provider.GetRequiredService<TunerPatrol>().LookAt(device),
            reception: provider.GetRequiredService<ReceptionBook>(),
            disks: provider.GetRequiredService<RecordingDisks>()
        ));
        builder.Services.AddSingleton(provider => new IdleReceptionMeasurer(
            provider.GetRequiredService<DriverConfiguration>(),
            provider.GetRequiredService<TunerSessionManager>(),
            provider.GetRequiredService<ReceptionBook>(),
            provider.GetRequiredService<IReceptionProbeFactory>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<IdleReceptionMeasurer>>()
        ));

        builder.Services.AddSingleton<RecordingEraser>();
        builder.Services.AddSingleton<StrayFileEraser>();

        builder.Services.AddSingleton<DriverLifecycle>();
        builder.Services.AddHostedService(provider =>
            provider.GetRequiredService<DriverLifecycle>()
        );
        builder.Services.AddHostedService(provider => provider.GetRequiredService<ReceptionStore>());
        builder.Services.AddHostedService<RecordingDisksStartup>();
        builder.Services.TryAddSingleton(MovePace.Default);
        builder.Services.TryAddSingleton<IMoveFiles, MoveFiles>();
        builder.Services.AddSingleton(provider => new RecordingMover(
            provider.GetRequiredService<RecordingDisks>(),
            provider.GetRequiredService<TunerSessionManager>(),
            provider.GetRequiredService<ILogger<RecordingMover>>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<MovePace>(),
            provider.GetRequiredService<IDiskRoom>(),
            provider.GetRequiredService<IMoveFiles>()
        ));
        builder.Services.AddHostedService(provider => provider.GetRequiredService<RecordingMover>());
        builder.Services.AddHostedService(provider =>
            provider.GetRequiredService<TunerSessionManager>()
        );
        builder.Services.AddHostedService(provider => provider.GetRequiredService<IdleReceptionMeasurer>());
        builder.Services.AddHostedService<TunerLedgerReconciler>();
        builder.Services.AddSingleton(provider =>
        {
            TunerSessionManager manager = provider.GetRequiredService<TunerSessionManager>();

            return new TunerPatrol(
                configuration,
                provider.GetRequiredService<TunerHardwareBook>(),
                TunerPresences.For(configuration),
                manager.OccupiedDevices,
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<TunerPatrol>>(),
                (device, present) =>
                {
                    manager.Looked(device, present);
                    provider.GetRequiredService<TunerDeviceFactory>().Looked(device, present);
                }
            );
        });
        builder.Services.AddHostedService(provider => provider.GetRequiredService<TunerPatrol>());
        builder.Services.AddHostedService<SocketPermissionGuard>();

        reshapeServices?.Invoke(builder.Services);

        WebApplication app = builder.Build();

        EndpointBoundary.Guard(app);
        DriverApi.Map(app);

        return DriverHostResult.Serving(app);
    }
}
