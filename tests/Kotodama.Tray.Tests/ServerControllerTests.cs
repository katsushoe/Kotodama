using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kotodama.Tray.Tests;

public sealed class ServerControllerTests
{
    [Theory]
    [InlineData("{\"httpUrl\":\"http://127.0.0.1:12345\"}", "http://127.0.0.1:12345/health")]
    [InlineData("{\"HttpUrl\":\"http://localhost:12345\"}", "http://localhost:12345/health")]
    [InlineData("{\"httpUrl\":\"https://example.com\"}", "http://127.0.0.1:39280/health")]
    [InlineData("{\"httpUrl\":\"file:///C:/test\"}", "http://127.0.0.1:39280/health")]
    [InlineData("{broken", "http://127.0.0.1:39280/health")]
    [InlineData("[]", "http://127.0.0.1:39280/health")]
    [InlineData("{}", "http://127.0.0.1:39280/health")]
    public void HealthUri_UsesOnlyValidLoopbackSettings(string json, string expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"kotodama-health-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, json);
            Assert.Equal(expected, ServerController.ResolveHealthUri(path).AbsoluteUri);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void HealthUri_MissingSettings_UsesDefault() => Assert.Equal("http://127.0.0.1:39280/health",
        ServerController.ResolveHealthUri(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json")).AbsoluteUri);

    [Theory]
    [InlineData(200, "{\"status\":\"ok\",\"version\":\"1.2.3\"}", true, "1.2.3")]
    [InlineData(201, "{\"status\":\"ok\"}", true, null)]
    [InlineData(200, "{\"status\":\"bad\"}", false, null)]
    [InlineData(503, "{\"status\":\"ok\"}", false, null)]
    [InlineData(200, "invalid", false, null)]
    [InlineData(200, "[]", false, null)]
    [InlineData(200, "{\"status\":false}", false, null)]
    public void HealthResponse_ClassifiesStatusAndVersion(int code, string body, bool running, string? version)
    {
        var result = ServerController.ClassifyHealth(code, body);
        Assert.Equal(running ? ServerState.Running : ServerState.Error, result.State);
        Assert.Equal(version, result.Version);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoHealthResponse_UsesExactPathProcessPresence(bool running)
    {
        using var http = new HttpClient(new ProbeHandler((_, _) => throw new HttpRequestException()));
        using var controller = Create(http, new FakeProcessControl { Running = running });
        Assert.Equal(running ? ServerState.NotResponding : ServerState.Stopped,
            (await controller.GetStatusAsync()).State);
    }

    [Fact]
    public async Task SlowSettingsRead_DoesNotConsumeHealthTimeout()
    {
        using var http = new HttpClient(new ProbeHandler((_, _) => Task.FromResult(Response())));
        using var controller = new ServerController("unused.exe", "missing.json", NullLogger.Instance, http,
            new FakeProcessControl { Running = true }, resolveHealthUri: () =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(2.5));
                return new Uri("http://127.0.0.1:39280/health");
            });
        Assert.Equal(ServerState.Running, (await controller.GetStatusAsync()).State);
    }

    [Fact]
    public async Task UnhealthyResponse_IsErrorEvenWithoutProcess()
    {
        using var http = new HttpClient(new ProbeHandler((_, _) => Task.FromResult(Response(HttpStatusCode.ServiceUnavailable))));
        using var controller = Create(http, new FakeProcessControl());
        Assert.Equal(ServerState.Error, (await controller.GetStatusAsync()).State);
    }

    [Fact]
    public async Task Start_WhenHealthy_DoesNotLaunchAnotherProcess()
    {
        using var http = new HttpClient(new ProbeHandler((_, _) => Task.FromResult(Response())));
        var process = new FakeProcessControl();
        using var controller = Create(http, process);
        Assert.Equal(ServerState.Running, (await controller.StartAsync()).State);
        Assert.Equal(0, process.Starts);
    }

    [Fact]
    public async Task StartStop_UsesHealthAndLeavesNoProcess()
    {
        var process = new FakeProcessControl();
        using var http = new HttpClient(new ProbeHandler((_, _) => process.Running
            ? Task.FromResult(Response()) : throw new HttpRequestException()));
        using var controller = Create(http, process);
        Assert.Equal(ServerState.Running, (await controller.StartAsync()).State);
        Assert.Equal(1, process.Starts);
        Assert.Equal(ServerState.Stopped, (await controller.StopAsync()).State);
        Assert.False(process.Running);
    }

    [Fact]
    public async Task Start_WhenDeadlineExpires_ReturnsErrorAndAllowsRetry()
    {
        using var http = new HttpClient(new ProbeHandler((_, _) => throw new HttpRequestException()));
        var process = new FakeProcessControl();
        using var controller = Create(http, process, TimeSpan.FromMilliseconds(70));
        Assert.Equal(ServerState.Error, (await controller.StartAsync()).State);
        Assert.Equal(ServerState.Error, (await controller.StartAsync()).State);
        Assert.Equal(1, process.Starts);
    }

    [Fact]
    public async Task Start_WhenProbeNeverReturns_DeadlineCancelsItAndRejectsDoubleOperation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new ProbeHandler(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Response();
        }));
        using var controller = Create(http, new FakeProcessControl(), TimeSpan.FromMilliseconds(200));
        var start = controller.StartAsync();
        await entered.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StopAsync());
        Assert.Equal(ServerState.Error, (await start).State);
    }

    [Fact]
    public async Task Stop_WhenHealthStillResponds_ReturnsError()
    {
        using var http = new HttpClient(new ProbeHandler((_, _) => Task.FromResult(Response())));
        using var controller = Create(http, new FakeProcessControl());
        Assert.Equal(ServerState.Error, (await controller.StopAsync()).State);
    }

    [Fact]
    public async Task Stop_WhenDeadlineExpires_ReturnsErrorAndReleasesOperationLock()
    {
        using var http = new HttpClient(new ProbeHandler((_, _) => throw new HttpRequestException()));
        var process = new FakeProcessControl { StopAction = token => Task.Delay(Timeout.InfiniteTimeSpan, token) };
        using var controller = new ServerController("unused.exe", "missing.json", NullLogger.Instance,
            http, process, stopTimeout: TimeSpan.FromMilliseconds(70));
        Assert.Equal(ServerState.Error, (await controller.StopAsync()).State);
        process.StopAction = null;
        Assert.Equal(ServerState.Stopped, (await controller.StopAsync()).State);
    }

    [Fact]
    public async Task ManagedHttpHost_TestInstallationSignal_ShutsDownGracefully()
    {
        var root = Path.Combine(Path.GetTempPath(), $"kotodama-shutdown-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var config = Path.Combine(root, "kotodama.json");
        await File.WriteAllTextAsync(config, "{}");
        try
        {
            var host = ServerShutdown.RunAsync([], new KotodamaSettings
            {
                SourcePath = config,
                DatabasePath = Path.Combine(root, "test.db"),
                LogDirectory = Path.Combine(root, "logs"),
                HttpUrl = "http://127.0.0.1:0",
                DreamTempStore = DreamTempStore.Memory,
            });
            // テスト出力先だけのイベントであり、インストール済みサーバーのイベントには触れません。
            using var signal = EventWaitHandle.OpenExisting(ServerShutdown.SignalName(
                Path.Combine(AppContext.BaseDirectory, "Kotodama.exe")));
            signal.Set();
            Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(15)));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessControl_CountsOnlyTheServerAndNotHookProcesses()
    {
        // テスト出力先のKotodama.exeを使い、インストール済みサーバーには触れません。
        var executable = Path.Combine(AppContext.BaseDirectory, "Kotodama.exe");
        var control = new ServerProcessControl(executable, NullLogger.Instance);
        // 標準入力を開いたままにして、フックのプロセスを動かし続けます。
        using var hook = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable)
        {
            ArgumentList = { "hook", "claude", "user-prompt-submit" },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        try
        {
            Assert.False(hook.HasExited);
            Assert.False(await control.IsRunningAsync(CancellationToken.None));
            Assert.Null(ServerShutdown.ReadProcessId(executable));

            var root = Path.Combine(Path.GetTempPath(), $"kotodama-process-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var config = Path.Combine(root, "kotodama.json");
            await File.WriteAllTextAsync(config, "{}");
            try
            {
                var host = ServerShutdown.RunAsync([], new KotodamaSettings
                {
                    SourcePath = config,
                    DatabasePath = Path.Combine(root, "test.db"),
                    LogDirectory = Path.Combine(root, "logs"),
                    HttpUrl = "http://127.0.0.1:0",
                    DreamTempStore = DreamTempStore.Memory,
                });
                Assert.True(await control.IsRunningAsync(CancellationToken.None));
                Assert.Equal(Environment.ProcessId, ServerShutdown.ReadProcessId(executable));
                using (var signal = EventWaitHandle.OpenExisting(ServerShutdown.SignalName(executable))) signal.Set();
                Assert.Equal(0, await host.WaitAsync(TimeSpan.FromSeconds(15)));
                Assert.False(await control.IsRunningAsync(CancellationToken.None));
                Assert.Null(ServerShutdown.ReadProcessId(executable));
                Assert.False(hook.HasExited);
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                Directory.Delete(root, recursive: true);
            }
        }
        finally
        {
            if (!hook.HasExited) hook.Kill();
        }
    }

    [Fact]
    public void ProcessPath_DoesNotMatchOtherInstallation()
    {
        var expected = Path.Combine(Path.GetTempPath(), "install-a", "Kotodama.exe");
        Assert.True(ServerProcessControl.MatchesPath(expected.ToUpperInvariant(), expected));
        Assert.False(ServerProcessControl.MatchesPath(Path.Combine(Path.GetTempPath(), "install-b", "Kotodama.exe"), expected));
        Assert.False(ServerProcessControl.MatchesPath(null, expected));
        Assert.NotEqual(ServerShutdown.SignalName(expected),
            ServerShutdown.SignalName(Path.Combine(Path.GetTempPath(), "install-b", "Kotodama.exe")));
    }

    private static ServerController Create(HttpClient client, FakeProcessControl process, TimeSpan? timeout = null) =>
        new("unused.exe", "missing-settings.json", NullLogger.Instance, client, process, timeout, TimeSpan.FromMilliseconds(10));

    private static HttpResponseMessage Response(HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent("{\"status\":\"ok\",\"version\":\"0.22.1.0\"}") };
}

internal sealed class ProbeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
}

internal sealed class FakeProcessControl : IServerProcessControl
{
    internal bool Running { get; set; }
    internal int Starts { get; private set; }
    internal Func<CancellationToken, Task>? StopAction { get; set; }
    public Task<bool> IsRunningAsync(CancellationToken cancellationToken) => Task.FromResult(Running);
    public Task StartAsync(CancellationToken cancellationToken) { Starts++; Running = true; return Task.CompletedTask; }
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (StopAction is not null) return StopAction(cancellationToken);
        Running = false;
        return Task.CompletedTask;
    }
}
