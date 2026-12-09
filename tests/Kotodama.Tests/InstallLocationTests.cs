using FluentAssertions;
using Xunit;

namespace Kotodama.Tests;

public sealed class InstallLocationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"kotodama-install-{Guid.NewGuid():N}");

    [Fact]
    public void Resolve_WhenNotRegistered_ReturnsDefaultDirectory()
    {
        InstallLocation.Resolve(null).Should().Be(@"C:\Kotodama");
    }

    [Theory]
    [InlineData(@"E:\Kotodama\", @"E:\Kotodama")]
    [InlineData(@"E:\Kotodama", @"E:\Kotodama")]
    [InlineData(@"D:\Apps\Kotodama\..\Kotodama\", @"D:\Apps\Kotodama")]
    public void Resolve_WhenRegistered_ReturnsNormalizedDirectory(string registered, string expected)
    {
        InstallLocation.Resolve(registered).Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(@"Kotodama\bin")]
    [InlineData(@"\Kotodama")]
    public void Resolve_WhenRegisteredValueIsNotAbsolute_Throws(string registered)
    {
        var action = () => InstallLocation.Resolve(registered);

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

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
