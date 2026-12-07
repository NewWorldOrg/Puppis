using System.Diagnostics.CodeAnalysis;

using Microsoft.Extensions.Logging;

namespace Puppis.Driver.Configuration;

public static class DriverStartup
{
    public const string ConfigurationPathVariable = "PUPPIS_DRIVER_CONFIG";

    public const string FormerConfigurationPathVariable = "CARINA_DRIVER_CONFIG";

    private static readonly string[] ConfigurationPathVariables =
    [
        ConfigurationPathVariable,
        FormerConfigurationPathVariable,
    ];

    public const string StateDirectoryVariable = "PUPPIS_DRIVER_STATE";

    public const int ConfigurationExitCode = 78;

    public const int StoppedEarlyExitCode = 70;

    public static string? ConfigurationPath(Func<string, string?>? environment = null)
    {
        Func<string, string?> read = environment ?? Environment.GetEnvironmentVariable;

        foreach (string variable in ConfigurationPathVariables)
        {
            if (read(variable) is { Length: > 0 } named)
            {
                return named;
            }
        }

        return null;
    }

    public static string? StateDirectory(Func<string, string?>? environment = null) =>
        (environment ?? Environment.GetEnvironmentVariable)(StateDirectoryVariable) is { Length: > 0 } named
            ? named
            : null;

    public static bool TryReadConfiguration(
        Func<DriverConfigurationResult> read,
        TextWriter error,
        string? path,
        [NotNullWhen(true)] out DriverConfiguration? configuration,
        out int exitCode
    )
    {
        DriverConfigurationResult result;

        try
        {
            result = read();
        }
        catch (Exception failure)
        {
            configuration = null;
            exitCode = StoppedEarlyExitCode;
            error.WriteLine(
                $"The driver configuration at '{path}' could not be checked because the check itself failed, which is a fault of the driver and not of the file: {failure}"
            );
            error.WriteLine("Nothing was opened and no socket was bound.");

            return false;
        }

        exitCode = Report(result, error, path);

        return result.TryGetConfiguration(out configuration, out _);
    }

    public static int Report(
        DriverConfigurationResult result,
        TextWriter error,
        string? path = null
    )
    {
        if (result.TryGetConfiguration(out _, out IReadOnlyList<string>? problems))
        {
            return 0;
        }

        error.WriteLine(
            path is null
                ? $"Neither {ConfigurationPathVariable} nor {FormerConfigurationPathVariable} names a configuration file:"
                : $"The driver configuration at '{path}' is not usable:"
        );

        foreach (string problem in problems)
        {
            error.WriteLine($"  {problem}");
        }

        error.WriteLine(
            "Nothing was opened and no socket was bound. Fix the settings above and start again."
        );

        return ConfigurationExitCode;
    }

    public static int ReportUnusableConfiguration(
        IReadOnlyList<string> problems,
        TextWriter error
    )
    {
        error.WriteLine("The driver may not serve what this configuration asks of it:");

        foreach (string problem in problems)
        {
            error.WriteLine($"  {problem}");
        }

        error.WriteLine("No socket was bound and no device was opened.");

        return ConfigurationExitCode;
    }

    public static int ReportUnusableSocket(IReadOnlyList<string> problems, TextWriter error)
    {
        error.WriteLine("The driver could not take the socket it answers on:");

        foreach (string problem in problems)
        {
            error.WriteLine($"  {problem}");
        }

        error.WriteLine("No socket was bound and no device was opened.");

        return StoppedEarlyExitCode;
    }

    public static int ReportFailure(Exception failure, TextWriter error)
    {
        error.WriteLine($"The driver stopped: {failure}");

        return StoppedEarlyExitCode;
    }

    public static void Announce(DriverConfiguration configuration, TextWriter output)
    {
        output.WriteLine(DriverShutdownBudget.From(configuration).Describe());

        if (configuration.Tuner?.Backend is not TunerBackend.Fake)
        {
            return;
        }

        output.WriteLine(
            "tuner.backend = fake: this driver produces synthetic transport stream, not broadcast."
        );
        output.WriteLine(
            "Nothing recorded here is a television programme. Set tuner.backend to dvb for real tuners."
        );
    }

    public static void Announce(DriverConfiguration configuration, ILogger logger)
    {
        DriverShutdownBudget budget = DriverShutdownBudget.From(configuration);

        logger.LogInformation(
            "The tuners are driven by the {Backend} backend, and a stop the driver is asked for may take {BudgetSeconds} s: {Budget}",
            configuration.Tuner?.Backend ?? TunerBackend.Unspecified,
            budget.TotalSeconds,
            budget.Describe()
        );

        if (configuration.Tuner?.Backend is not TunerBackend.Fake)
        {
            return;
        }

        logger.LogWarning(
            "tuner.backend is fake: this driver produces a synthetic transport stream, not broadcast, and nothing recorded here is a television programme. Set tuner.backend to dvb for real tuners."
        );
    }

    public static int ExitCodeFor(bool stopWasAsked) =>
        stopWasAsked ? 0 : StoppedEarlyExitCode;
}
