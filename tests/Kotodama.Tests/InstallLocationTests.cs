using FluentAssertions;
using Xunit;

namespace Kotodama.Tests;

public sealed class InstallLocationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"kotodama-install-{Guid.NewGuid():N}");

    [Fact]
    public void Resolve_WhenNotRegistered_ReturnsDefaultDirectory()
    {
        InstallLocation.Resolve(null, null).Should().Be(@"C:\Kotodama");
    }

    [Theory]
    [InlineData("bin")]
    [InlineData(@"BIN\")]
    public void Resolve_WhenNotRegisteredAndProgramIsInstalled_ReturnsProgramInstallDirectory(string folder)
    {
        CreateConfiguration();

        InstallLocation.Resolve(null, Path.Combine(_root, folder)).Should().Be(_root);
    }

    [Fact]
    public void Resolve_WhenNotRegisteredAndConfigurationIsMissing_ReturnsDefaultDirectory()
    {
        InstallLocation.Resolve(null, Path.Combine(_root, "bin")).Should().Be(@"C:\Kotodama");
    }

    [Theory]
    [InlineData("app")]
    [InlineData(@"bin\Release")]
    public void Resolve_WhenNotRegisteredAndProgramIsNotInBin_ReturnsDefaultDirectory(string folder)
    {
        CreateConfiguration();

        InstallLocation.Resolve(null, Path.Combine(_root, folder)).Should().Be(@"C:\Kotodama");
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\bin")]
    public void Resolve_WhenNotRegisteredAndProgramIsNearDriveRoot_DoesNotThrow(string programDirectory)
    {
        var action = () => InstallLocation.Resolve(null, programDirectory);

        action.Should().NotThrow();
    }

    [Fact]
    public void Resolve_WhenRegistered_IgnoresProgramDirectory()
    {
        CreateConfiguration();

        InstallLocation.Resolve(@"E:\Kotodama\", Path.Combine(_root, "bin")).Should().Be(@"E:\Kotodama");
    }

    [Theory]
    [InlineData(@"E:\Kotodama\", @"E:\Kotodama")]
    [InlineData(@"E:\Kotodama", @"E:\Kotodama")]
    [InlineData(@"D:\Apps\Kotodama\..\Kotodama\", @"D:\Apps\Kotodama")]
    public void Resolve_WhenRegistered_ReturnsNormalizedDirectory(string registered, string expected)
    {
        InstallLocation.Resolve(registered, null).Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(@"Kotodama\bin")]
    [InlineData(@"\Kotodama")]
    public void Resolve_WhenRegisteredValueIsNotAbsolute_Throws(string registered)
    {
        var action = () => InstallLocation.Resolve(registered, null);

        action.Should().Throw<InvalidOperationException>().WithMessage("*absolute path*");
    }

    [Fact]
    public void ConfigurationPath_UsesConfigFolderUnderInstallDirectory()
    {
        KotodamaSettings.ConfigurationPath.Should().Be(Path.Combine(InstallLocation.Directory, "config", "kotodama.json"));
    }

    [Fact]
    public void Load_WhenInstallerTemplateIsUsed_ResolvesDataAndLogsUnderInstallDirectory()
    {
        var config = Path.Combine(_root, "config");
        Directory.CreateDirectory(config);
        var path = Path.Combine(config, "kotodama.json");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "installer", "kotodama.json"), path);

        var settings = KotodamaSettings.Load(path);

        settings.DatabasePath.Should().Be(Path.Combine(_root, "data", "kotodama.db"));
        settings.LogDirectory.Should().Be(Path.Combine(_root, "logs"));
    }

    private void CreateConfiguration()
    {
        var config = Path.Combine(_root, "config");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "kotodama.json"), "{}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
