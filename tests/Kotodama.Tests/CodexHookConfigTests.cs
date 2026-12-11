using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Kotodama.Tests;

public sealed class CodexHookConfigTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"kotodama-codex-hooks-{Guid.NewGuid():N}");

    [Fact]
    public void Update_ExistingHooks_AppendsKotodamaHooksAndPreservesExistingHooks()
    {
        var path = CreateSettings("""
            {
              "hooks": {
                "Stop": [{ "hooks": [{ "type": "command", "command": "other-tool stop" }] }]
              }
            }
            """);

        CodexHookConfig.Update(path, @"C:\Kotodama\bin\Kotodama.exe");

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var stopHooks = document.RootElement.GetProperty("hooks").GetProperty("Stop");
        stopHooks.GetArrayLength().Should().Be(2);
        stopHooks[0].GetProperty("hooks")[0].GetProperty("command").GetString().Should().Be("other-tool stop");
        stopHooks[1].GetProperty("hooks")[0].GetProperty("commandWindows").GetString()
            .Should().Contain("hook codex stop --integration-id kotodama");
    }

    [Fact]
    public void Update_Repeated_DoesNotDuplicateKotodamaHooks()
    {
        var path = CreateSettings("{}");

        CodexHookConfig.Update(path, @"C:\Kotodama\bin\Kotodama.exe");
        CodexHookConfig.Update(path, @"C:\Kotodama\bin\Kotodama.exe");

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        document.RootElement.GetProperty("hooks").GetProperty("UserPromptSubmit").GetArrayLength().Should().Be(1);
        document.RootElement.GetProperty("hooks").GetProperty("Stop").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void Update_WhenExecutableMoved_RetargetsKotodamaHooksAndKeepsTheirSettings()
    {
        var path = CreateSettings("{}");
        CodexHookConfig.Update(path, @"C:\Kotodama\bin\Kotodama.exe");
        var json = File.ReadAllText(path).Replace("\"timeout\": 10", "\"timeout\": 30");
        File.WriteAllText(path, json);

        CodexHookConfig.Update(path, @"E:\Kotodama\bin\Kotodama.exe");

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var (eventName, argument) in new[] { ("UserPromptSubmit", "user-prompt-submit"), ("Stop", "stop") })
        {
            var matchers = document.RootElement.GetProperty("hooks").GetProperty(eventName);
            matchers.GetArrayLength().Should().Be(1);
            var hook = matchers[0].GetProperty("hooks")[0];
            var expected = CodexHookConfig.BuildCommand(@"E:\Kotodama\bin\Kotodama.exe", argument);
            hook.GetProperty("command").GetString().Should().Be(expected);
            hook.GetProperty("commandWindows").GetString().Should().Be(expected);
            hook.GetProperty("timeout").GetInt32().Should().Be(30);
        }
        File.ReadAllText(path).Should().NotContain(@"C:\\Kotodama");
    }

    [Fact]
    public void Update_WhenDuplicateKotodamaHooksExist_KeepsOneAndOtherHooks()
    {
        var oldCommand = CodexHookConfig.BuildCommand(@"C:\Kotodama\bin\Kotodama.exe", "stop");
        var newCommand = CodexHookConfig.BuildCommand(@"E:\Kotodama\bin\Kotodama.exe", "stop");
        var path = CreateSettings($$"""
            {
              "hooks": {
                "Stop": [
                  { "hooks": [{ "type": "command", "command": {{JsonSerializer.Serialize(oldCommand)}} }, { "type": "command", "command": "other-tool stop" }] },
                  { "hooks": [{ "type": "command", "command": {{JsonSerializer.Serialize(newCommand)}} }] }
                ]
              }
            }
            """);

        CodexHookConfig.Update(path, @"E:\Kotodama\bin\Kotodama.exe");

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var commands = document.RootElement.GetProperty("hooks").GetProperty("Stop").EnumerateArray()
            .SelectMany(matcher => matcher.GetProperty("hooks").EnumerateArray())
            .Select(hook => hook.GetProperty("command").GetString()).ToArray();
        commands.Should().BeEquivalentTo([newCommand, "other-tool stop"]);
    }

    [Fact]
    public void Remove_MixedHooks_RemovesOnlyKotodamaHooks()
    {
        var path = CreateSettings("""
            {
              "description": "existing",
              "hooks": {
                "Stop": [{ "hooks": [{ "type": "command", "command": "other-tool stop" }] }]
              }
            }
            """);
        CodexHookConfig.Update(path, @"C:\Kotodama\bin\Kotodama.exe");

        CodexHookConfig.Remove(path);

        File.ReadAllText(path).Should().Contain("other-tool stop").And.NotContain("--integration-id kotodama");
    }

    private string CreateSettings(string json)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "hooks.json");
        File.WriteAllText(path, json);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
