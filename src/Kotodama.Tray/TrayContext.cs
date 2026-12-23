using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Kotodama.Tray;

/// <summary>通知領域から、同梱のHTTPサーバープロセスを管理します。</summary>
internal sealed partial class TrayContext : ApplicationContext
{
    private readonly KotodamaSettings _settings;
    private readonly ILogger _logger;
    private readonly bool _skipStartupUpdate;
    private readonly ServerController _controller;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly EventWaitHandle _stopSignal = new(false, EventResetMode.AutoReset, @"Local\Kotodama.Tray.Stop");
    private ServerStatus _serverStatus = new(ServerState.Unknown);
    private bool _closing;
    private bool _changingServer;
    private bool _refreshing;
    private bool _polling;
    private int _statusRevision;
    private int _healthFailures;
    private bool _started;
    private bool _shutdownRequested;
    private bool _disposed;
    internal int ExitCode { get; private set; }

    /// <summary>MCPサーバー状態を読み直してランプへ反映する既定の間隔です。</summary>
    internal static readonly TimeSpan DefaultStatusPollInterval = TimeSpan.FromSeconds(15);

    /// <summary>「応答なし」と表示するまでに必要な、連続した無応答の回数です。</summary>
    private const int NotRespondingThreshold = 2;

    internal TrayContext(KotodamaSettings settings, ILogger logger, bool skipStartupUpdate,
        ServerController? controller = null, TimeSpan? statusPollInterval = null)
    {
        _settings = settings;
        _logger = logger;
        _skipStartupUpdate = skipStartupUpdate;
        _controller = controller ?? new ServerController(Path.Combine(AppContext.BaseDirectory, "Kotodama.exe"),
            KotodamaSettings.ConfigurationPath, logger);
        InitializeComponent();
        _statusPoll.Interval = (int)(statusPollInterval ?? DefaultStatusPollInterval).TotalMilliseconds;
    }

    private async void StartupTick(object? sender, EventArgs e)
    {
        if (_stopSignal.WaitOne(0)) _shutdownRequested = true;
        if (_shutdownRequested)
        {
            if (!_changingServer && !_closing)
            {
                // 終了に失敗しても次の停止要求を受け付けられるよう、タイマーは止めずに要求だけを消費します。
                // 停止要求の後はサーバーを起動しません。
                _shutdownRequested = false;
                _started = true;
                ExitClicked(sender, e);
            }
            return;
        }
        if (_started) return;
        _started = true;
        // 起動直後の判定が一時的な失敗でも、その後の実際の状態をランプへ反映し続けます。
        _statusPoll.Start();
        await OperateAsync(start: true, notify: false);
        if (_settings.AutoUpdate && !_skipStartupUpdate && !_closing) _ = CheckForUpdatesAsync();
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            var installer = await StartupUpdate.DownloadAsync(_logger, _lifetime.Token);
            if (installer is null || _closing || _changingServer) return;
            _closing = true;
            _menu.Enabled = false;
            await EnsureServerStoppedAsync("update");
            StartupUpdate.LaunchInstaller(installer, _settings.LogDirectory);
            ExitThread();
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "[Update] Automatic update failed.");
            if (!_closing) return;
            _closing = false;
            _menu.Enabled = true;
            await OperateAsync(start: true, notify: false);
        }
    }

    private async void ServerMenuOpened(object? sender, EventArgs e) => await RefreshStatusAsync(notify: false);
    private async void StatusPollTick(object? sender, EventArgs e) => await PollStatusAsync();
    private async void CheckClicked(object? sender, EventArgs e) => await RefreshStatusAsync(notify: true);
    private async void StartClicked(object? sender, EventArgs e) => await OperateAsync(start: true);

    private async void StopClicked(object? sender, EventArgs e)
    {
        if (!_stopServer.Enabled || !ConfirmStop()) return;
        await OperateAsync(start: false);
    }

    private bool ConfirmStop() => MessageBox.Show(TrayText.Get("StopConfirmation"), "Kotodama",
        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    /// <summary>
    /// 定期確認でサーバー状態を読み直します。メニューの操作可否は変えず、確認中に利用者の操作が始まった場合は結果を捨てます。
    /// </summary>
    private async Task PollStatusAsync()
    {
        if (_closing || _changingServer || _refreshing || _polling) return;
        _polling = true;
        var revision = _statusRevision;
        try
        {
            var status = await _controller.GetStatusAsync(_lifetime.Token);
            var discarded = _closing || _changingServer || revision != _statusRevision;
            if (!discarded && !ConfirmStatus(status))
            {
                _logger.LogInformation("[Tray] Health did not respond; keeping {State} until the next periodic check.",
                    Describe(_serverStatus));
                return;
            }
            if (status == _serverStatus) return;
            if (discarded)
            {
                // 表示が古いまま残る原因を調べられるよう、変化を検出したのに反映しなかったことを残します。
                _logger.LogInformation("[Tray] Periodic status check found {State}, but discarded it (closing: {Closing}, changing: {Changing}, superseded: {Superseded}).",
                    Describe(status), _closing, _changingServer, revision != _statusRevision);
                return;
            }
            _statusRevision++;
            SetStatus(status, "poll");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) { _logger.LogError(exception, "[Tray] Periodic status check failed."); }
        finally { _polling = false; }
    }

    /// <summary>
    /// 読み直した状態を表示してよいかを返します。PCの混雑による一時的な遅れを障害と表示しないよう、無応答だけは連続した回数で確定します。
    /// </summary>
    private bool ConfirmStatus(ServerStatus status)
    {
        _healthFailures = status.State == ServerState.NotResponding ? _healthFailures + 1 : 0;
        return status.State != ServerState.NotResponding || _healthFailures >= NotRespondingThreshold;
    }

    private async Task RefreshStatusAsync(bool notify)
    {
        if (_closing || _changingServer || _refreshing) return;
        _refreshing = true;
        _statusRevision++;
        UpdateServerCommands();
        try
        {
            ServerStatus status;
            do
            {
                // 利用者が結果を待っているため、無応答なら次の定期確認を待たずに続けて確かめます。
                status = await _controller.GetStatusAsync(_lifetime.Token);
                if (_closing || _changingServer) return;
            }
            while (!ConfirmStatus(status));
            SetStatus(status, notify ? "check" : "menu");
            if (notify) Notify(StatusText(status), status.State == ServerState.Running);
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[Tray] Status check failed.");
            if (!_closing && !_changingServer)
            {
                SetStatus(new(ServerState.Error), notify ? "check" : "menu");
                if (notify) Notify(StatusText(_serverStatus), false);
            }
        }
        finally
        {
            _refreshing = false;
            UpdateServerCommands();
        }
    }

    private async Task OperateAsync(bool start, bool notify = true)
    {
        if (_closing || _changingServer) return;
        _changingServer = true;
        _statusRevision++;
        _status.Text = TrayText.Get(start ? "ServerStarting" : "ServerStopping");
        _icon.Text = TrayText.Get(start ? "TrayStarting" : "TrayStopping");
        UpdateServerCommands();
        try
        {
            var status = start ? await _controller.StartAsync(_lifetime.Token)
                : await _controller.StopAsync(_lifetime.Token);
            if (_closing) return;
            SetStatus(status, start ? "start" : "stop");
            var success = status.State == (start ? ServerState.Running : ServerState.Stopped);
            ExitCode = success ? 0 : 1;
            if (notify) Notify(success ? TrayText.Get(start ? "StartSucceeded" : "StopSucceeded")
                : TrayText.Get("ServerOperationFailed"), success);
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[Tray] Server operation failed.");
            ExitCode = 1;
            if (!_closing)
            {
                SetStatus(new(ServerState.Error), start ? "start" : "stop");
                if (notify) Notify(TrayText.Get("ServerOperationFailed"), false);
            }
        }
        finally
        {
            _changingServer = false;
            UpdateServerCommands();
        }
    }

    private async void RestartClicked(object? sender, EventArgs e)
    {
        if (!_restart.Enabled || !ConfirmStop()) return;
        await OperateAsync(start: false, notify: false);
        if (_serverStatus.State == ServerState.Stopped) await OperateAsync(start: true);
        else Notify(TrayText.Get("ServerOperationFailed"), false);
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
        try { using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[Tray] Could not open selected path.");
            MessageBox.Show(TrayText.Get("UnexpectedError"), "Kotodama", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async void ExitClicked(object? sender, EventArgs e)
    {
        if (_closing || _changingServer) return;
        _closing = true;
        _menu.Enabled = false;
        try
        {
            await EnsureServerStoppedAsync("exit");
            ExitThread();
        }
        catch (Exception exception) when (_disposed)
        {
            // 停止を待つ間にトレイ自体が破棄された場合は、破棄済みのアイコンやメニューに触れません。
            _logger.LogInformation(exception, "[Tray] The tray was disposed before the exit completed.");
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[Tray] Exit failed.");
            _closing = false;
            _menu.Enabled = true;
            SetStatus(new(ServerState.Error), "exit");
            Notify(TrayText.Get("ServerOperationFailed"), false);
        }
    }

    /// <summary>
    /// 終了・更新の前にサーバーを止めます。Healthが停止を示さなくても、このインストール先のサーバープロセスが
    /// 残っていなければ続行します（同じポートで別のプロセスが応答している場合など）。
    /// </summary>
    private async Task EnsureServerStoppedAsync(string purpose)
    {
        var status = await _controller.StopAsync(_lifetime.Token);
        if (status.State == ServerState.Stopped) return;
        if (await _controller.IsProcessRunningAsync(_lifetime.Token))
            throw new InvalidOperationException($"The server did not stop (state: {status.State}).");
        _logger.LogWarning("[Tray] The server process has exited, but Health reported {State}. Continuing with {Purpose}.",
            status.State, purpose);
    }

    internal static string StatusText(ServerStatus status) => status.State == ServerState.Running
        ? string.IsNullOrWhiteSpace(status.Version) ? TrayText.Get("ServerRunning")
            : string.Format(TrayText.Get("ServerRunningVersion"), status.Version)
        : TrayText.Get("Server" + status.State);

    /// <summary>
    /// 状態をメニューとアイコンへ反映します。状態が変わった時は、変化前後と契機（poll、menu、check、start、stop、exit）をログへ残します。
    /// </summary>
    private void SetStatus(ServerStatus status, string source)
    {
        if (status != _serverStatus)
            _logger.LogInformation("[Tray] Status changed from {Previous} to {Current} ({Source}).",
                Describe(_serverStatus), Describe(status), source);
        _serverStatus = status;
        if (status.State != ServerState.NotResponding) _healthFailures = 0;
        _status.Text = StatusText(status);
        _status.Image = _serverMenu.Image = _led.For(status.State);
        _icon.Icon = _statusIcons.For(status.State);
        var tooltip = TrayText.Get("Tray" + status.State);
        _icon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;
        UpdateServerCommands();
    }

    private static string Describe(ServerStatus status) =>
        string.IsNullOrWhiteSpace(status.Version) ? status.State.ToString() : $"{status.State} {status.Version}";

    private void Notify(string message, bool success) => _icon.ShowBalloonTip(5000, "Kotodama", message,
        success ? ToolTipIcon.Info : ToolTipIcon.Warning);

    private void UpdateServerCommands()
    {
        var available = !_closing && !_changingServer;
        _start.Enabled = available && _serverStatus.State != ServerState.Running;
        _stopServer.Enabled = available && _serverStatus.State != ServerState.Stopped;
        _check.Enabled = available && !_refreshing;
        _restart.Enabled = _exit.Enabled = available;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _closing = true;
            _lifetime.Cancel();
            _icon.Visible = false;
            _components?.Dispose();
            _statusIcons?.Dispose();
            _applicationIcon?.Dispose();
            _led.Dispose();
            _controller.Dispose();
            _stopSignal.Dispose();
            _lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
