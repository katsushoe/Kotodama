using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kotodama.Tray.Tests;

public sealed class ServerMenuTests
{
    [Theory]
    [InlineData(ServerState.Unknown, true, true)]
    [InlineData(ServerState.Running, false, true)]
    [InlineData(ServerState.NotResponding, true, true)]
    [InlineData(ServerState.Error, true, true)]
    [InlineData(ServerState.Stopped, true, false)]
    public void Status_UpdatesBothLampsAndCommands(object stateValue, bool canStart, bool canStop)
    {
        var state = (ServerState)stateValue;
        OnUiThread(context =>
        {
            Invoke(context, "SetStatus", new ServerStatus(state, "1.2.3"), "test");
            var status = Field<ToolStripLabel>(context, "_status");
            var parent = Field<ToolStripMenuItem>(context, "_serverMenu");
            Assert.False(status.CanSelect);
            Assert.True(status.Enabled);
            Assert.Same(parent.Image, status.Image);
            Assert.Equal(TrayContext.StatusText(new(state, "1.2.3")), status.Text);
            Assert.Equal(canStart, Field<ToolStripMenuItem>(context, "_start").Enabled);
            Assert.Equal(canStop, Field<ToolStripMenuItem>(context, "_stopServer").Enabled);
            Assert.Equal(6, parent.DropDownItems.Count);
            var productName = Assert.IsType<ToolStripLabel>(parent.DropDownItems[0]);
            Assert.Equal("Kotodama", productName.Text);
            Assert.False(productName.CanSelect);
            Assert.Same(status, parent.DropDownItems[1]);
            Assert.IsType<ToolStripSeparator>(parent.DropDownItems[2]);
            Assert.Equal(TrayText.Get("Tray" + state), Field<NotifyIcon>(context, "_icon").Text);
            Assert.Same(Field<TrayStatusIcons>(context, "_statusIcons").For(state), Field<NotifyIcon>(context, "_icon").Icon);
            var menu = Field<ContextMenuStrip>(context, "_menu");
            Assert.Same(parent, menu.Items[^3]);
            Assert.IsType<ToolStripSeparator>(menu.Items[^2]);
        });
    }

    [Theory]
    [InlineData("ja", "MCPサーバー: 稼働中（1.2.3）", "状態: 未確認", "Kotodama：MCPサーバー稼働中")]
    [InlineData("en", "MCP server: running (1.2.3)", "Status: unknown", "Kotodama: MCP server running")]
    public void Resources_ProvideBothLanguages(string language, string running, string unknown, string tooltip)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            Assert.Equal(running, TrayContext.StatusText(new(ServerState.Running, "1.2.3")));
            Assert.Equal(unknown, TrayContext.StatusText(new(ServerState.Unknown)));
            Assert.Equal(tooltip, TrayText.Get("TrayRunning"));
            Assert.Contains("Codex", TrayText.Get("StopConfirmation"));
            Assert.Contains("Claude Code", TrayText.Get("StopConfirmation"));
            Assert.Contains("Kotodama", TrayText.Get("StopConfirmation"));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public void Busy_DisablesBothOperationsAndExit()
    {
        OnUiThread(context =>
        {
            typeof(TrayContext).GetField("_changingServer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(context, true);
            Invoke(context, "SetStatus", new ServerStatus(ServerState.Running), "test");
            Assert.False(Field<ToolStripMenuItem>(context, "_start").Enabled);
            Assert.False(Field<ToolStripMenuItem>(context, "_stopServer").Enabled);
            Assert.False(Field<ToolStripMenuItem>(context, "_exit").Enabled);
        });
    }

    [Fact]
    public void StatusPoll_WhenStatusChanges_UpdatesLampsWithoutOpeningMenu()
    {
        OnUiThread(context =>
        {
            Assert.Equal((int)TrayContext.DefaultStatusPollInterval.TotalMilliseconds,
                Field<System.Windows.Forms.Timer>(context, "_statusPoll").Interval);
            Run(context, "PollStatusAsync");
            Assert.Equal(ServerState.Stopped, Field<ServerStatus>(context, "_serverStatus").State);
            Assert.Same(Field<TrayStatusIcons>(context, "_statusIcons").For(ServerState.Stopped), Field<NotifyIcon>(context, "_icon").Icon);
            Assert.Equal(TrayContext.StatusText(new(ServerState.Stopped)), Field<ToolStripLabel>(context, "_status").Text);
            Assert.True(Field<ToolStripMenuItem>(context, "_check").Enabled);
        });
    }

    [Fact]
    public void StatusPoll_WhenStatusChanges_LogsTransitionWithSource()
    {
        var logger = new ListLogger();
        OnUiThread(context =>
        {
            Run(context, "PollStatusAsync");
            Run(context, "PollStatusAsync");
        }, logger: logger);
        Assert.Equal(["[Tray] Status changed from Unknown to Stopped (poll)."], logger.Messages);
    }

    [Fact]
    public void StatusPoll_WhenChangeIsDiscarded_LogsReason()
    {
        // 定期確認の応答待ちの間に利用者の操作が始まった場合を再現します。
        var logger = new ListLogger();
        TrayContext? current = null;
        using var health = new HttpClient(new ProbeHandler((_, _) =>
        {
            typeof(TrayContext).GetField("_changingServer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(current, true);
            throw new HttpRequestException();
        }));
        OnUiThread(context =>
        {
            current = context;
            Run(context, "PollStatusAsync");
            Assert.Equal(ServerState.Unknown, Field<ServerStatus>(context, "_serverStatus").State);
        }, health: health, logger: logger);
        var message = Assert.Single(logger.Messages);
        Assert.Equal("[Tray] Periodic status check found Stopped, but discarded it (closing: False, changing: True, superseded: False).", message);
    }

    [Fact]
    public void StatusPoll_WhenHealthFailsTwiceInARow_ShowsNotResponding()
    {
        var logger = new ListLogger();
        using var health = Health(true, false, false);
        OnUiThread(context =>
        {
            Run(context, "PollStatusAsync");
            Run(context, "PollStatusAsync");
            Assert.Equal(ServerState.Running, Field<ServerStatus>(context, "_serverStatus").State);
            Assert.Same(Field<TrayStatusIcons>(context, "_statusIcons").For(ServerState.Running), Field<NotifyIcon>(context, "_icon").Icon);
            Run(context, "PollStatusAsync");
            Assert.Equal(ServerState.NotResponding, Field<ServerStatus>(context, "_serverStatus").State);
        }, new FakeProcessControl { Running = true }, health, logger);
        Assert.Equal(["[Tray] Status changed from Unknown to Running (poll).",
            "[Tray] Health did not respond; keeping Running until the next periodic check.",
            "[Tray] Status changed from Running to NotResponding (poll)."], logger.Messages);
    }

    [Fact]
    public void StatusPoll_WhenHealthRecoversBetweenFailures_KeepsRunning()
    {
        using var health = Health(true, false, true, false);
        OnUiThread(context =>
        {
            for (var index = 0; index < 4; index++) Run(context, "PollStatusAsync");
            Assert.Equal(ServerState.Running, Field<ServerStatus>(context, "_serverStatus").State);
        }, new FakeProcessControl { Running = true }, health);
    }

    [Theory]
    [InlineData(true, "Running")]
    [InlineData(false, "NotResponding")]
    public void MenuRefresh_WhenHealthFailsOnce_ChecksAgainImmediately(bool secondAnswers, string expected)
    {
        using var health = Health(false, secondAnswers);
        OnUiThread(context =>
        {
            Run(context, "RefreshStatusAsync", false);
            Assert.Equal(expected, Field<ServerStatus>(context, "_serverStatus").State.ToString());
        }, new FakeProcessControl { Running = true }, health);
    }

    [Fact]
    public void StatusPoll_AfterServerOperation_CountsFailuresFromZero()
    {
        using var health = Health(true, false, true, false);
        OnUiThread(context =>
        {
            Run(context, "PollStatusAsync");
            Run(context, "PollStatusAsync");
            Run(context, "OperateAsync", true, false);
            Run(context, "PollStatusAsync");
            Assert.Equal(ServerState.Running, Field<ServerStatus>(context, "_serverStatus").State);
        }, new FakeProcessControl { Running = true }, health);
    }

    [Fact]
    public void StatusPoll_WhenServerOperationRunning_KeepsCurrentStatus()
    {
        OnUiThread(context =>
        {
            typeof(TrayContext).GetField("_changingServer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(context, true);
            Run(context, "PollStatusAsync");
            Assert.Equal(ServerState.Unknown, Field<ServerStatus>(context, "_serverStatus").State);
        });
    }

    [Fact]
    public void Dispose_WhenApplicationAndOwnerBothDispose_DoesNotThrow()
    {
        OnUiThread(context => context.Dispose());
    }

    [Fact]
    public void Led_ExportsFourTransparentPillsAndReusesImages()
    {
        using var led = new StatusLed();
        var states = new[] { ServerState.Running, ServerState.NotResponding, ServerState.Error, ServerState.Stopped };
        var output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/status-led"));
        Directory.CreateDirectory(output);
        using var preview = new Bitmap(640, 180);
        using var graphics = Graphics.FromImage(preview);
        graphics.Clear(Color.White);
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        for (var index = 0; index < states.Length; index++)
        {
            var bitmap = (Bitmap)led.For(states[index]);
            Assert.Same(bitmap, led.For(states[index]));
            Assert.Equal(new Size(16, 16), bitmap.Size);
            Assert.Equal(0, bitmap.GetPixel(8, 0).A);
            Assert.NotEqual(0, bitmap.GetPixel(8, 8).A);
            Assert.True(bitmap.GetPixel(8, 6).GetBrightness() > bitmap.GetPixel(8, 9).GetBrightness());
            bitmap.Save(Path.Combine(output, states[index] + ".png"), ImageFormat.Png);
            graphics.DrawImage(bitmap, index * 160 + 16, 8, 128, 128);
            graphics.DrawString(states[index].ToString(), SystemFonts.DefaultFont, Brushes.Black, index * 160 + 8, 150);
        }
        Assert.Same(led.For(ServerState.Stopped), led.For(ServerState.Unknown));
        preview.Save(Path.Combine(output, "preview.png"), ImageFormat.Png);
    }

    [Fact]
    public void StopRequest_WhenExitFails_KeepsTrayAndHandlesNextRequest()
    {
        var process = new FakeProcessControl { Running = true, StopAction = _ => Task.CompletedTask };
        OnUiThread(context =>
        {
            var startup = Field<System.Windows.Forms.Timer>(context, "_startup");
            startup.Start();
            RequestStop(context);
            WaitUntil(() => !Field<bool>(context, "_closing") && Field<ToolStripMenuItem>(context, "_exit").Enabled);
            Assert.Equal(ServerState.Error, Field<ServerStatus>(context, "_serverStatus").State);
            Assert.True(startup.Enabled, "The stop signal must still be watched after a failed exit.");
            Assert.True(Field<bool>(context, "_started"), "A stop request must not start the server afterwards.");
            Assert.Equal(0, process.Starts);

            process.StopAction = null;
            var exited = false;
            context.ThreadExit += (_, _) => exited = true;
            RequestStop(context);
            WaitUntil(() => exited);
            Assert.False(process.Running);
        }, process);
    }

    [Fact]
    public void Exit_WhenHealthStillAnswersButOwnProcessExited_Exits()
    {
        var process = new FakeProcessControl { Running = true };
        using var http = new HttpClient(new ProbeHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"ok\"}") })));
        OnUiThread(context =>
        {
            var exited = false;
            context.ThreadExit += (_, _) => exited = true;
            Invoke(context, "ExitClicked", null!, EventArgs.Empty);
            WaitUntil(() => exited);
            Assert.False(process.Running);
            Assert.False(Field<ContextMenuStrip>(context, "_menu").Enabled);
        }, process, http);
    }

    [Fact]
    public void Exit_WhenDisposedWhileStopping_DoesNotTouchDisposedIcon()
    {
        var logger = new ListLogger();
        var process = new FakeProcessControl { Running = true, StopAction = token => Task.Delay(Timeout.Infinite, token) };
        OnUiThread(context =>
        {
            Invoke(context, "ExitClicked", null!, EventArgs.Empty);
            context.Dispose();
            WaitUntil(() => logger.Messages.Count > 0);
        }, process, logger: logger);
        Assert.Equal(["[Tray] The tray was disposed before the exit completed."], logger.Messages);
    }

    /// <summary>呼び出しごとに、指定した順で正常応答（true）か無応答（false）を返すHealthです。</summary>
    private static HttpClient Health(params bool[] answers)
    {
        var next = 0;
        return new(new ProbeHandler((_, _) => answers[next++]
            ? Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"status\":\"ok\"}") })
            : throw new HttpRequestException()));
    }

    private static void RequestStop(TrayContext context)
    {
        typeof(TrayContext).GetField("_shutdownRequested", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(context, true);
        Invoke(context, "StartupTick", null!, EventArgs.Empty);
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) Application.DoEvents();
        Assert.True(condition(), "The expected state was not reached.");
    }

    private static void OnUiThread(Action<TrayContext> check, FakeProcessControl? process = null, HttpClient? health = null,
        ILogger? logger = null)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                using var refused = new HttpClient(new ProbeHandler((_, _) => throw new HttpRequestException()));
                using var controller = new ServerController("unused.exe", "missing.json", NullLogger.Instance,
                    health ?? refused, process ?? new FakeProcessControl(), stopTimeout: TimeSpan.FromSeconds(2));
                using var context = new TrayContext(new KotodamaSettings(), logger ?? NullLogger.Instance, true, controller);
                Field<System.Windows.Forms.Timer>(context, "_startup").Stop();
                check(context);
            }
            catch (Exception exception) { failure = exception; }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "UI test timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static T Field<T>(TrayContext context, string name) =>
        (T)typeof(TrayContext).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(context)!;

    private static void Run(TrayContext context, string name, params object[] args)
    {
        var task = (Task)Invoke(context, name, args)!;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted && DateTime.UtcNow < deadline) Application.DoEvents();
        Assert.True(task.IsCompleted, name + " did not complete.");
        task.GetAwaiter().GetResult();
    }

    private static object? Invoke(TrayContext context, string name, params object[] args) =>
        typeof(TrayContext).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(context, args);
}

/// <summary>Information以上のログ本文を記録するテスト用ロガーです。</summary>
internal sealed class ListLogger : ILogger
{
    private readonly List<string> _messages = [];
    internal IReadOnlyList<string> Messages { get { lock (_messages) return [.. _messages]; } }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        lock (_messages) _messages.Add(formatter(state, exception));
    }
}
