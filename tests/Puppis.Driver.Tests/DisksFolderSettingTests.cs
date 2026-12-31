using Puppis.Driver.Configuration;

namespace Puppis.Driver.Tests;

public sealed class DisksFolderSettingTests
{
    private static string Written(string? disksFolder, string outputRoot = "/srv/recordings") =>
        $$"""
        {
          {{(disksFolder is null ? string.Empty : $"\"disksFolder\": {disksFolder},")}}
          "socketPath": "/run/carina/driver.sock",
          "outputRoots": [
            { "name": "primary", "path": "{{outputRoot}}" },
            { "name": "archive", "path": "/mnt/archive" }
          ],
          "tuner": { "backend": "fake" },
          "devices": [{ "id": "adapter0", "kind": "terrestrial" }]
        }
        """;

    private static DriverConfigurationResult Read(string? disksFolder, string outputRoot = "/srv/recordings") =>
        DriverConfigurationReader.Read(Written(disksFolder, outputRoot));

    [Fact]
    public void LeftOutTheFolderDisksAreLookedForInIsTheDefault()
    {
        DriverConfigurationResult result = Read(null);

        Assert.Empty(result.Problems);
        Assert.Equal("/srv/disks", DriverConfiguration.DefaultDisksFolder);
        Assert.Equal(DriverConfiguration.DefaultDisksFolder, result.Configuration?.DisksFolder);
    }

    [Theory]
    [InlineData("/mnt/disks")]
    [InlineData("/srv/recordings-disks")]
    [InlineData("/srv/disks/")]
    public void AWrittenFolderIsKept(string folder)
    {
        DriverConfigurationResult result = Read($"\"{folder}\"");

        Assert.Empty(result.Problems);
        Assert.Equal(folder, result.Configuration?.DisksFolder);
    }

    [Theory]
    [InlineData("\"disks\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    public void AFolderThatIsNotAnAbsolutePathIsAProblemOfThatSetting(string written)
    {
        Assert.Contains(
            Read(written).Problems,
            problem => problem.StartsWith("disksFolder: expected an absolute path", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData("/srv/recordings")]
    [InlineData("/srv/recordings/")]
    [InlineData("/srv/recordings/disks")]
    [InlineData("/srv")]
    [InlineData("/")]
    [InlineData("/mnt/archive/more/disks")]
    public void AFolderThatIsAnOutputRootOrInsideOneOrAroundOneIsAProblemOfThatSetting(string folder)
    {
        Assert.Contains(
            Read($"\"{folder}\"").Problems,
            problem => problem.StartsWith("disksFolder: ", StringComparison.Ordinal)
                && problem.Contains("outputRoots[", StringComparison.Ordinal)
        );
    }

    [Theory]
    [InlineData("/srv")]
    [InlineData("/")]
    [InlineData("/srv/disks")]
    [InlineData("/srv/disks/first")]
    public void AFileThatDoesNotNameTheFolderIsStillReadWhenAnOutputRootLiesAroundTheDefaultOrInsideIt(string outputRoot)
    {
        DriverConfigurationResult result = Read(null, outputRoot: outputRoot);

        Assert.Empty(result.Problems);
        Assert.Equal(DriverConfiguration.DefaultDisksFolder, result.Configuration?.DisksFolder);
    }

    [Fact]
    public void TheDefaultFolderWrittenOutIsAProblemWhenAnOutputRootLiesAroundIt()
    {
        Assert.Contains(
            Read("\"/srv/disks\"", outputRoot: "/srv").Problems,
            problem => problem.StartsWith("disksFolder: ", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void AMisspelledSettingIsStillNamedAsOneTheDriverDoesNotHave()
    {
        Assert.Contains(
            DriverConfigurationReader.Read(Written(null).Replace("\"socketPath\"", "\"diskFolder\": \"/x\", \"socketPath\"", StringComparison.Ordinal)).Problems,
            problem => problem.StartsWith("diskFolder:", StringComparison.Ordinal)
        );
    }
}
