using System.Security.Cryptography;
using System.Text;

namespace Kotodama;

/// <summary>インストール先ごとに独立したHTTPホストの通常停止を通知します。</summary>
internal static class ServerShutdown
{
    internal static string SignalName(string executablePath) => "Local\\Kotodama.Server." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executablePath).ToUpperInvariant())));

    internal static async Task<int> RunAsync(string[] args, KotodamaSettings settings)
    {
        if (!OperatingSystem.IsWindows()) return await KotodamaApplication.RunHttpAsync(args, settings);
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset,
            SignalName(Path.Combine(AppContext.BaseDirectory, "Kotodama.exe")));
        using var stop = new CancellationTokenSource();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(signal,
            (_, _) => requested.TrySetResult(), null, Timeout.InfiniteTimeSpan, executeOnlyOnce: true);
        try
        {
            var host = KotodamaApplication.RunHttpAsync(args, settings, stop.Token);
            if (await Task.WhenAny(host, requested.Task) == requested.Task) await stop.CancelAsync();
            return await host;
        }
        finally
        {
            registration.Unregister(null);
        }
    }
}
