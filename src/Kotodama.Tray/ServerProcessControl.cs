using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Kotodama.Tray;

internal interface IServerProcessControl
{
    Task<bool> IsRunningAsync(CancellationToken cancellationToken);
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

internal sealed class ServerProcessControl(string serverPath, ILogger logger) : IServerProcessControl
{
    internal static bool MatchesPath(string? candidate, string expected) => candidate is not null &&
        string.Equals(Path.GetFullPath(candidate), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);

    public Task<bool> IsRunningAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        var processes = FindProcesses();
        try { return processes.Count > 0; }
        finally { foreach (var process in processes) process.Dispose(); }
    }, cancellationToken);

    public Task StartAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        using var process = Process.Start(new ProcessStartInfo(serverPath)
        {
            WorkingDirectory = Path.GetDirectoryName(serverPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("The Kotodama server did not start.");
    }, cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Task.Run(() =>
        {
            try
            {
                using var signal = EventWaitHandle.OpenExisting(ServerShutdown.SignalName(serverPath));
                signal.Set();
            }
            catch (WaitHandleCannotBeOpenedException exception)
            {
                logger.LogDebug(exception, "[Tray] No graceful shutdown signal is available.");
            }
        }, cancellationToken);
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10)
            && await IsRunningAsync(cancellationToken)) await Task.Delay(250, cancellationToken);
        var remaining = await Task.Run(FindProcesses, cancellationToken);
        try
        {
            foreach (var process in remaining)
            {
                try
                {
                    // フルパスで確認したサーバーだけを終了し、子プロセスへは波及させません。
                    process.Kill();
                    await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
                }
                catch (InvalidOperationException exception)
                {
                    logger.LogDebug(exception, "[Tray] Server exited before termination.");
                }
            }
        }
        finally { foreach (var process in remaining) process.Dispose(); }
        if (await IsRunningAsync(cancellationToken)) throw new TimeoutException("The server did not stop.");
    }

    private List<Process> FindProcesses()
    {
        var result = new List<Process>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(serverPath)))
        {
            try
            {
                if (MatchesPath(process.MainModule?.FileName, serverPath))
                {
                    result.Add(process);
                    continue;
                }
            }
            catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
            {
                logger.LogDebug(exception, "[Tray] Could not inspect a candidate server process.");
            }
            process.Dispose();
        }
        return result;
    }
}
