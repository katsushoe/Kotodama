using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kotodama.Tray.Tests;

public sealed class ServerMenuTests
{
    [Theory]
    [InlineData("Starting", false, false, false)]
    [InlineData("Running", true, false, true)]
    [InlineData("Stopping", false, false, false)]
    [InlineData("Stopped", false, true, false)]
    [InlineData("Failed", false, true, false)]
    public void Status_ChangesLedAndCommands(string status, bool running, bool canStart, bool canStop)
    {
        OnUiThread(context =>
        {
            Invoke(context, "SetStatus", status);
            var item = Field<ToolStripMenuItem>(context, "_status");
            Assert.Equal(running ? "状態: ON" : "状態: OFF", item.Text);
            Assert.Equal((running ? Color.LimeGreen : Color.FromArgb(64, 64, 64)).ToArgb(),
                ((Bitmap)item.Image!).GetPixel(8, 8).ToArgb());
            Assert.True(item.Enabled);
            Assert.Equal(canStart, Field<ToolStripMenuItem>(context, "_start").Enabled);
            Assert.Equal(canStop, Field<ToolStripMenuItem>(context, "_stopServer").Enabled);
            var menu = Field<ToolStripMenuItem>(context, "_serverMenu");
            Assert.Equal("Server", menu.Text);
            Assert.Equal(new[] { "状態: " + (running ? "ON" : "OFF"), "起動", "終了" },
                menu.DropDownItems.Cast<ToolStripItem>().Select(child => child.Text));
        });
    }

    [Theory]
    [InlineData("_changingServer")]
    [InlineData("_closing")]
    public void BusyOrClosing_DisablesCommands(string field)
    {
        OnUiThread(context =>
        {
            SetField(context, field, true);
            Invoke(context, "SetStatus", "Running");
            Assert.False(Field<ToolStripMenuItem>(context, "_start").Enabled);
            Assert.False(Field<ToolStripMenuItem>(context, "_stopServer").Enabled);
            Assert.False(Field<ToolStripMenuItem>(context, "_restart").Enabled);
        });
    }

    [Fact]
    public void StopServer_PreservesTrayAndAllowsStartingAgain()
    {
        OnUiThread(context =>
        {
            SetField(context, "_stop", new CancellationTokenSource());
            SetField(context, "_server", Task.CompletedTask);
            Invoke(context, "SetStatus", "Running");
            var stop = (Task)Invoke(context, "StopServerAsync")!;
            Assert.True(stop.IsCompletedSuccessfully);
            Assert.Null(Field<Task?>(context, "_server"));
            Assert.True(Field<NotifyIcon>(context, "_icon").Visible);
            Assert.True(Field<ToolStripMenuItem>(context, "_start").Enabled);
            Assert.False(Field<ToolStripMenuItem>(context, "_stopServer").Enabled);
            Assert.Equal("状態: OFF", Field<ToolStripMenuItem>(context, "_status").Text);
        });
    }

    [Fact]
    public void HttpHost_StartStopStart_UpdatesMenuAndRejectsDuplicateStart()
    {
        OnUiThread(context =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"kotodama-tray-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var config = Path.Combine(root, "kotodama.json");
            File.WriteAllText(config, "{}");
            SetField(context, "_settings", new KotodamaSettings
            {
                DatabasePath = Path.Combine(root, "test.db"),
                LogDirectory = Path.Combine(root, "logs"),
                SourcePath = config,
                HttpUrl = "http://127.0.0.1:0",
                DreamTempStore = DreamTempStore.Memory,
                AutoUpdate = false,
            });
            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    Invoke(context, "StartServer");
                    PumpUntil(() => Field<string>(context, "_serverStatus") is "Running" or "Failed");
                    Assert.Equal("Running", Field<string>(context, "_serverStatus"));
                    var server = Field<Task>(context, "_server");
                    Invoke(context, "StartServer");
                    Assert.Same(server, Field<Task>(context, "_server"));
                    Assert.False(Field<ToolStripMenuItem>(context, "_start").Enabled);
                    Field<ToolStripMenuItem>(context, "_stopServer").PerformClick();
                    PumpUntil(() => Field<string>(context, "_serverStatus") == "Stopped");
                    Assert.True(Field<NotifyIcon>(context, "_icon").Visible);
                    Assert.True(Field<ToolStripMenuItem>(context, "_start").Enabled);
                }
            }
            finally
            {
                var stop = (Task)Invoke(context, "StopServerAsync")!;
                PumpUntil(() => stop.IsCompleted);
                Assert.True(stop.IsCompletedSuccessfully);
                SqliteConnection.ClearAllPools();
                Directory.Delete(root, recursive: true);
            }
        });
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition() && timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Assert.True(condition(), "Server state did not change before the timeout.");
    }

    private static void OnUiThread(Action<TrayContext> check)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                using var context = new TrayContext(new KotodamaSettings(), NullLogger.Instance, true);
                Field<System.Windows.Forms.Timer>(context, "_startup").Stop();
                check(context);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)), "UI test timed out.");
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static T Field<T>(TrayContext context, string name) =>
        (T)typeof(TrayContext).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(context)!;

    private static void SetField(TrayContext context, string name, object value) =>
        typeof(TrayContext).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(context, value);

    private static object? Invoke(TrayContext context, string name, params object[] args) =>
        typeof(TrayContext).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(context, args);
}
