using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kotodama.Tray;

internal enum ServerState { Unknown, Running, NotResponding, Error, Stopped }
internal sealed record ServerStatus(ServerState State, string? Version = null);

/// <summary>Healthに基づき、同じインストール先のサーバーを管理します。</summary>
internal sealed class ServerController : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<Uri> _resolveHealthUri;
    private readonly ILogger _logger;
    private readonly IServerProcessControl _process;
    private readonly TimeSpan _startTimeout;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _stopTimeout;
    private int _operating;

    internal ServerController(string serverPath, string configPath, ILogger logger,
        HttpClient? http = null, IServerProcessControl? process = null,
        TimeSpan? startTimeout = null, TimeSpan? pollInterval = null, TimeSpan? stopTimeout = null,
        Func<Uri>? resolveHealthUri = null)
    {
        _resolveHealthUri = resolveHealthUri ?? (() => ResolveHealthUri(configPath, logger));
        _logger = logger;
        _ownsHttp = http is null;
        _http = http ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        _process = process ?? new ServerProcessControl(serverPath, logger);
        _startTimeout = startTimeout ?? TimeSpan.FromSeconds(20);
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
        _stopTimeout = stopTimeout ?? TimeSpan.FromSeconds(14);
    }

    internal static Uri ResolveHealthUri(string configPath, ILogger? logger = null)
    {
        var url = ServerSettings.DefaultHttpUrl;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(configPath));
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var property in document.RootElement.EnumerateObject())
                    if (property.Name.Equals("httpUrl", StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.String)
                        url = property.Value.GetString() ?? url;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            (logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
                .LogDebug(exception, "[Tray] Using the default Health URL because settings are unavailable.");
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsLoopback
            || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo))
            uri = new Uri(ServerSettings.DefaultHttpUrl);
        return new UriBuilder(uri.Scheme, uri.Host, uri.Port, "/health").Uri;
    }

    internal static ServerStatus ClassifyHealth(int statusCode, string body)
    {
        if (statusCode is < 200 or > 299) return new(ServerState.Error);
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.String || status.GetString() != "ok")
                return new(ServerState.Error);
            return new(ServerState.Running, root.TryGetProperty("version", out var version)
                && version.ValueKind == JsonValueKind.String ? version.GetString() : null);
        }
        catch (JsonException) { return new(ServerState.Error); }
    }

    internal async Task<ServerStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        // 設定ファイルの読み込みはディスクの混雑で遅れることがあるため、UIスレッドで待たず、Healthの制限時間にも含めません。
        var healthUri = await Task.Run(_resolveHealthUri, cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var response = await _http.GetAsync(healthUri, timeout.Token);
            return ClassifyHealth((int)response.StatusCode,
                await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogDebug(exception, "[Tray] Health did not respond.");
            return new(await _process.IsRunningAsync(cancellationToken)
                ? ServerState.NotResponding : ServerState.Stopped);
        }
    }

    /// <summary>このインストール先のサーバープロセスが残っているかを返します。</summary>
    internal Task<bool> IsProcessRunningAsync(CancellationToken cancellationToken = default) =>
        _process.IsRunningAsync(cancellationToken);

    internal async Task<ServerStatus> StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _operating, 1, 0) != 0)
            throw new InvalidOperationException("A server operation is already in progress.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_startTimeout);
            try
            {
                var current = await GetStatusAsync(deadline.Token);
                if (current.State == ServerState.Running) return current;
                if (!await _process.IsRunningAsync(deadline.Token)) await _process.StartAsync(deadline.Token);
                while (true)
                {
                    var status = await GetStatusAsync(deadline.Token);
                    if (status.State == ServerState.Running) return status;
                    await Task.Delay(_pollInterval, deadline.Token);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new(ServerState.Error);
            }
        }
        finally { Volatile.Write(ref _operating, 0); }
    }

    internal async Task<ServerStatus> StopAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _operating, 1, 0) != 0)
            throw new InvalidOperationException("A server operation is already in progress.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_stopTimeout);
            try
            {
                await _process.StopAsync(deadline.Token).WaitAsync(deadline.Token);
                var status = await GetStatusAsync(deadline.Token);
                return status.State == ServerState.Stopped ? status : new(ServerState.Error);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new(ServerState.Error);
            }
        }
        finally { Volatile.Write(ref _operating, 0); }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
