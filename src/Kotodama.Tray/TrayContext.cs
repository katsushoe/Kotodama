using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Kotodama.Tray;

/// <summary>ユーザーセッション内でHTTPホストと通知領域アイコンを管理します。</summary>
internal sealed partial class TrayContext : ApplicationContext
{
    private KotodamaSettings _settings;
    private readonly ILogger _logger;
    private readonly SynchronizationContext _ui;
    private readonly bool _skipStartupUpdate;
    private CancellationTokenSource? _stop;
    private Task? _server;
    private bool _closing;
    private bool _changingServer;
    private string _serverStatus = "Starting";
    private readonly EventWaitHandle _stopSignal = new(false, EventResetMode.AutoReset, @"Local\Kotodama.Tray.Stop");
    private bool _started;
    internal int ExitCode { get; private set; }

    internal TrayContext(KotodamaSettings settings, ILogger logger, bool skipStartupUpdate)
    {
        _settings = settings;
        _logger = logger;
        _skipStartupUpdate = skipStartupUpdate;
        _ui = SynchronizationContext.Current!;
        InitializeComponent();
    }

    private void StartupTick(object? sender, EventArgs e)
    {
        if (_stopSignal.WaitOne(0))
        {
            _startup.Stop();
            ExitClicked(sender, e);
            return;
        }
        if (_started) return;
        _started = true;
        StartServer();
        if (_settings.AutoUpdate && !_skipStartupUpdate) _ = CheckForUpdatesAsync();
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            var installer = await StartupUpdate.DownloadAsync(_logger, CancellationToken.None);
            if (installer is null || _closing) return;
            _closing = true;
            _menu.Enabled = false;
            await StopServerAsync();
            StartupUpdate.LaunchInstaller(installer, _settings.LogDirectory);
            ExitThread();
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "[Update] Automatic update failed.");
            if (_closing)
            {
                _closing = false;
                _menu.Enabled = true;
                if (_server is null) StartServer();
            }
        }
    }

    private void StartServer()
    {
        if (_closing || _server is { IsCompleted: false }) return;
        _stop?.Dispose();
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        SetStatus("Starting");
        _server = Task.Run(async () =>
        {
            try
            {
                await KotodamaApplication.RunHttpAsync([], _settings, token,
                    () => PostStatus("Running"));
                PostStatus("Stopped");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _logger.LogInformation("[Tray] Host stopped.");
                PostStatus("Stopped");
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "[Tray] HTTP host failed.");
                PostStatus("Failed");
            }
        });

        void PostStatus(string resource) => _ui.Post(_ =>
        {
            if (_closing || _stop?.Token != token || token.IsCancellationRequested) return;
            if (resource == "Failed") ExitCode = 1;
            SetStatus(resource);
        }, null);
    }

    private async Task StopServerAsync()
    {
        if (_stop is not null) await _stop.CancelAsync();
        if (_server is not null) await _server;
        _stop?.Dispose();
        _stop = null;
        _server = null;
        SetStatus("Stopped");
    }

    private void StartClicked(object? sender, EventArgs e)
    {
        if (!_start.Enabled) return;
        try
        {
            _settings = KotodamaSettings.Load(KotodamaSettings.ConfigurationPath);
            ExitCode = 0;
            StartServer();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[Tray] Start failed.");
            ExitCode = 1;
            SetStatus("Failed");
        }
    }

    private async void StopClicked(object? sender, EventArgs e)
    {
        if (!_stopServer.Enabled) return;
        _changingServer = true;
        _exit.Enabled = false;
        SetStatus("Stopping");
        try
        {
            await StopServerAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[Tray] Stop failed.");
            ExitCode = 1;
            SetStatus("Failed");
        }
        finally
        {
            _changingServer = false;
            _exit.Enabled = true;
            UpdateServerCommands();
        }
    }

    private async void RestartClicked(object? sender, EventArgs e)
    {
        if (!_restart.Enabled) return;
        _changingServer = true;
        SetStatus("Stopping");
        _exit.Enabled = false;
        try
        {
            await StopServerAsync();
            _settings = KotodamaSettings.Load(KotodamaSettings.ConfigurationPath);
            ExitCode = 0;
            StartServer();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[Tray] Restart failed.");
            ExitCode = 1;
            SetStatus("Failed");
        }
        finally
        {
            _changingServer = false;
            UpdateServerCommands();
            _exit.Enabled = true;
        }
    }

    private void LogsClicked(object? sender, EventArgs e) => OpenPath(_settings.LogDirectory);
    private void ConfigClicked(object? sender, EventArgs e)
    {
        try
        {
            using var dialog = new SettingsForm(KotodamaSettings.Load(KotodamaSettings.ConfigurationPath)) { Icon = _applicationIcon };
            dialog.ShowDialog();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[Tray] Could not open settings.");
            MessageBox.Show(TrayText.Get("UnexpectedError"), "Kotodama", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void AboutClicked(object? sender, EventArgs e)
    {
        using var dialog = new AboutForm(_applicationIcon);
        dialog.ShowDialog();
    }

    private void OpenPath(string path)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[Tray] Could not open selected path.");
            MessageBox.Show(TrayText.Get("UnexpectedError"), "Kotodama", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void ExitClicked(object? sender, EventArgs e)
    {
        _closing = true;
        _menu.Enabled = false;
        await StopServerAsync();
        ExitThread();
    }

    private void SetStatus(string resource)
    {
        _serverStatus = resource;
        var running = resource == "Running";
        _status.Text = string.Format(TrayText.Get("ServerStatus"), running ? "ON" : "OFF");
        _status.Image = running ? _runningLed : _stoppedLed;
        _status.ToolTipText = TrayText.Get(resource);
        _icon.Text = TrayText.Get(resource);
        UpdateServerCommands();
    }

    private void UpdateServerCommands()
    {
        var active = _serverStatus == "Running";
        var available = !_closing && !_changingServer && _serverStatus is not ("Starting" or "Stopping");
        _start.Enabled = available && !active;
        _stopServer.Enabled = available && active;
        _restart.Enabled = available;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _icon.Visible = false;
            _components?.Dispose();
            _applicationIcon?.Dispose();
            _runningLed?.Dispose();
            _stoppedLed?.Dispose();
            _stop?.Dispose();
            _stopSignal.Dispose();
        }
        base.Dispose(disposing);
    }
}
