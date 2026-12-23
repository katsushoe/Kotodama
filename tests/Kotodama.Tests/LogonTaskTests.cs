using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace Kotodama.Tests;

public sealed class LogonTaskTests
{
    private const string UserSid = "S-1-5-21-1-2-3-1001";
    private const string TrayPath = @"E:\Tools & Apps\Kotodama\bin\Kotodama.Tray.exe";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void CreateDefinition_StartsTrayAtLogonOfThatUserWithoutElevation()
    {
        var task = XDocument.Parse(LogonTask.CreateDefinition(TrayPath, UserSid, enabled: true)).Root!;

        task.Element(Ns + "Triggers")!.Elements().Should().ContainSingle()
            .Which.Name.Should().Be(Ns + "LogonTrigger");
        task.Descendants(Ns + "UserId").Select(element => element.Value).Should().Equal(UserSid, UserSid);
        task.Descendants(Ns + "LogonType").Single().Value.Should().Be("InteractiveToken");
        task.Descendants(Ns + "RunLevel").Single().Value.Should().Be("LeastPrivilege");
        task.Descendants(Ns + "Command").Single().Value.Should().Be(TrayPath);
        task.Descendants(Ns + "WorkingDirectory").Single().Value.Should().Be(@"E:\Tools & Apps\Kotodama\bin");
        task.Descendants(Ns + "Arguments").Should().BeEmpty();
    }

    [Fact]
    public void CreateDefinition_ForResidentApplication_HasNoTimeLimitOrPowerCondition()
    {
        var settings = XDocument.Parse(LogonTask.CreateDefinition(TrayPath, UserSid, enabled: true)).Root!.Element(Ns + "Settings")!;

        settings.Element(Ns + "ExecutionTimeLimit")!.Value.Should().Be("PT0S");
        settings.Element(Ns + "DisallowStartIfOnBatteries")!.Value.Should().Be("false");
        settings.Element(Ns + "StopIfGoingOnBatteries")!.Value.Should().Be("false");
        settings.Element(Ns + "MultipleInstancesPolicy")!.Value.Should().Be("IgnoreNew");
        settings.Element(Ns + "Priority")!.Value.Should().Be("5");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IsDisabled_ReflectsEnabledSettingOfDefinition(bool enabled)
    {
        LogonTask.IsDisabled(LogonTask.CreateDefinition(TrayPath, UserSid, enabled)).Should().Be(!enabled);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(new byte[0], false)]
    [InlineData(new byte[] { 2, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 6, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 3, 0, 0, 0 }, true)]
    public void IsRunEntryDisabled_ReadsFirstByte(byte[]? value, bool expected)
    {
        LogonTask.IsRunEntryDisabled(value).Should().Be(expected);
    }

    [Fact]
    public void GetTaskName_IsDistinctPerUserAndFromLegacyTask()
    {
        LogonTask.GetTaskName(UserSid).Should().Be($"Kotodama Tray {UserSid}").And.NotBe(UserIntegration.LegacyTaskName);
    }

    [Fact]
    public async Task RegisterAsync_WhenTrayIsMissing_FailsWithoutRegistering()
    {
        var act = () => LogonTask.RegisterAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));

        await act.Should().ThrowAsync<FileNotFoundException>();
    }
}
