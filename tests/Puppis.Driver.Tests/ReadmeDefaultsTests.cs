using System.Globalization;

using Puppis.Driver.Configuration;
using Puppis.Driver.Reception;

namespace Puppis.Driver.Tests;

public sealed class ReadmeDefaultsTests
{
    [Fact]
    public void TheSocketPathTheReadmeCallsTheDefaultIsTheOneTheDriverUses()
    {
        Assert.Contains(
            $"既定は `{DriverConfiguration.DefaultSocketPath}`",
            Row("socketPath"),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void TheSocketGroupTheReadmeCallsTheDefaultIsTheOneTheDriverUses()
    {
        Assert.Contains(
            $"既定は {DriverConfiguration.DefaultSocketGroupId.ToString(CultureInfo.InvariantCulture)}",
            Row("socketGroupId"),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void TheFolderTheReadmeSaysDisksAreLookedForInIsTheOneTheDriverUses()
    {
        Assert.Contains(
            $"既定は `{DriverConfiguration.DefaultDisksFolder}`",
            Row("disksFolder"),
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void TheVariableTheReadmeNamesForTheConfigurationIsTheOneTheDriverReads()
    {
        Assert.Contains(
            RepositoryFiles.Lines("README.md"),
            line => line.Contains($"`{DriverStartup.ConfigurationPathVariable}`", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void TheVariableTheReadmeNamesForTheStateDirectoryIsTheOneTheDriverReads()
    {
        Assert.Contains(
            RepositoryFiles.Lines("README.md"),
            line => line.StartsWith($"| `{DriverStartup.StateDirectoryVariable}`(環境変数) |", StringComparison.Ordinal)
        );
        Assert.Contains(
            RepositoryFiles.Lines("README.md"),
            line => line.Contains($"`{ReceptionStore.FileName}`", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void WhetherIdleTunersAreMeasuredByDefaultIsWhatTheReadmeSays()
    {
        Assert.True(TunerSettings.DefaultMeasureWhileIdle);
        Assert.Contains("既定は `true`", Row("tuner.measureWhileIdle"), StringComparison.Ordinal);
    }

    private static string Row(string key)
    {
        string prefix = $"| `{key}` |";
        string? row = Array.Find(
            RepositoryFiles.Lines("README.md"),
            line => line.StartsWith(prefix, StringComparison.Ordinal)
        );

        Assert.True(row is not null, $"README.md no longer has a row for `{key}`.");

        return row;
    }
}
