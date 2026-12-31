using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Serialization.Metadata;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Puppis.Contracts;
using Puppis.Driver.Configuration;
using Puppis.Driver.Ipc;

namespace Puppis.Driver.Tests;

public sealed class DriverUnderTest : IAsyncDisposable
{
    private readonly string root;

    private IHost host;

    private DriverUnderTest(
        IHost host,
        string root,
        DriverConfiguration configuration,
        string configurationPath,
        string? stateDirectory
    )
    {
        this.host = host;
        this.root = root;
        Configuration = configuration;
        ConfigurationPath = configurationPath;
        StateDirectory = stateDirectory;
    }

    public string? StateDirectory { get; }

    public DriverConfiguration Configuration { get; }

    public string ConfigurationPath { get; }

    public void RewriteLedger(DriverConfiguration configuration) =>
        File.WriteAllText(
            ConfigurationPath,
            DriverConfigurationWriter.Serialize(configuration)
        );

    public void CorruptLedger() =>
        File.WriteAllText(ConfigurationPath, "{ not the configuration at all }");

    public async Task RestartOnTheSameLedger()
    {
        await host.StopAsync(TimeSpan.FromSeconds(20));
        host.Dispose();

        ClearTheInheritedUrls();

        DriverConfiguration? saved = DriverConfigurationReader.Parse(File.ReadAllText(ConfigurationPath));

        Assert.NotNull(saved);

        DriverHostResult built = DriverHost.Create(
            [],
            saved,
            configurationPath: ConfigurationPath,
            stateDirectory: StateDirectory
        );

        Assert.True(built.TryGetHost(out IHost? restarted), string.Join(" ", built.Problems));

        host = restarted;

        await host.StartAsync();
    }

    public string SocketPath => Configuration.SocketPath!;

    public static DriverConfiguration ConfigurationIn(string root)
    {
        string recordings = Path.Combine(root, "recordings");
        Directory.CreateDirectory(recordings);

        return new DriverConfiguration(
            Path.Combine(root, "driver.sock"),
            [new OutputRootSettings("primary", recordings)],
            6,
            new TunerSettings(TunerBackend.Fake),
            [
                new DeviceSettings("fake-terrestrial", DeviceKind.Terrestrial),
                new DeviceSettings("fake-satellite", DeviceKind.Satellite),
                new DeviceSettings("fake-spare", DeviceKind.Terrestrial, Enabled: false),
            ],
            SocketGroupId: (int)UnixFile.CurrentGroupId(),
            DisksFolder: Path.Combine(root, "disks")
        );
    }

    public static string LedgerIn(string root, DriverConfiguration configuration)
    {
        string path = Path.Combine(root, "driver.json");

        File.WriteAllText(path, DriverConfigurationWriter.Serialize(configuration));

        return path;
    }

    public static string NewRoot() =>
        Directory.CreateTempSubdirectory("carina-driver-").FullName;

    public static async Task<DriverUnderTest> Start(
        string[]? args = null,
        Action<IServiceCollection>? reshapeServices = null,
        Func<DriverConfiguration, DriverConfiguration>? reshape = null,
        bool keepsState = false
    )
    {
        ClearTheInheritedUrls();

        string root = NewRoot();
        string? stateDirectory = keepsState ? Directory.CreateDirectory(Path.Combine(root, "state")).FullName : null;
        DriverConfiguration configuration = (reshape ?? (given => given))(ConfigurationIn(root));
        string configurationPath = LedgerIn(root, configuration);
        DriverHostResult built = DriverHost.Create(
            args ?? [],
            configuration,
            reshapeServices,
            configurationPath,
            stateDirectory: stateDirectory
        );

        Assert.True(built.TryGetHost(out IHost? host), string.Join(" ", built.Problems));

        await host.StartAsync();

        return new DriverUnderTest(host, root, configuration, configurationPath, stateDirectory);
    }

    public static void ClearTheInheritedUrls()
    {
        Environment.SetEnvironmentVariable(TcpBindingGate.UrlsVariable, null);
        Environment.SetEnvironmentVariable(TcpBindingGate.HttpPortsVariable, null);
        Environment.SetEnvironmentVariable(TcpBindingGate.HttpsPortsVariable, null);
        Environment.SetEnvironmentVariable("DOTNET_URLS", null);
        Environment.SetEnvironmentVariable("URLS", null);
    }

    public T Service<T>()
        where T : notnull => (T)host.Services.GetService(typeof(T))!;

    public Task BeginStop() => host.StopAsync(CancellationToken.None);

    public HttpClient Client()
    {
        string path = SocketPath;

        return new HttpClient(
            new SocketsHttpHandler
            {
                ConnectCallback = async (_, cancellationToken) =>
                {
                    var socket = new Socket(
                        AddressFamily.Unix,
                        SocketType.Stream,
                        ProtocolType.Unspecified
                    );

                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), cancellationToken);

                    return new NetworkStream(socket, ownsSocket: true);
                },
            }
        )
        {
            BaseAddress = new Uri("http://driver"),
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    public static async Task<T?> Read<T>(HttpResponseMessage response, JsonTypeInfo<T> typeInfo) =>
        await response.Content.ReadFromJsonAsync(typeInfo);

    public static HttpContent Body(StartSessionRequest request) =>
        JsonContent.Create(request, DriverJson.Context.StartSessionRequest);

    public static StartSessionRequest Live(string sessionId, string? deviceId = null) =>
        new()
        {
            SessionId = SessionId.Parse(sessionId),
            Purpose = SessionPurpose.Live,
            Tuning = new TuningRequest(TunerKind.Terrestrial, 55),
            DeviceId = deviceId,
        };

    public static StartSessionRequest Recording(
        string sessionId,
        DateTimeOffset endsAt,
        string outputRoot = "primary",
        string? recordingId = null
    ) =>
        new()
        {
            SessionId = SessionId.Parse(sessionId),
            Purpose = SessionPurpose.Recording,
            Tuning = new TuningRequest(TunerKind.Terrestrial, 55),
            OutputRoot = outputRoot,
            EndsAt = endsAt,
            RecordingId = recordingId ?? $"k-{sessionId}",
        };

    public async ValueTask DisposeAsync()
    {
        try
        {
            await host.StopAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            host.Dispose();

            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
