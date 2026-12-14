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

    /// <summary>
    /// サーバーとして動いているかを、サーバーだけが作る停止イベントの有無で判定します。
    /// 同じ実行ファイルで動くフックやコマンド（hook、call等）は数えません。
    /// </summary>
    public Task<bool> IsRunningAsync(CancellationToken cancellationToken) =>
        Task.Run(() => ServerShutdown.IsRunning(serverPath), cancellationToken);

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
        var processId = ServerShutdown.ReadProcessId(serverPath);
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
        // 停止イベントが消えた後も、ファイルを解放し終えるまでサーバープロセスの終了を待ちます。
        while (deadline.Elapsed < TimeSpan.FromSeconds(10) && processId is { } id
            && await Task.Run(() => IsServerProcessAlive(id), cancellationToken)) await Task.Delay(250, cancellationToken);
        var remaining = await Task.Run(() => FindServerProcesses(processId), cancellationToken);
        try
        {
            foreach (var process in remaining)
            {
                try
                {
                    // サーバーと確認したプロセスだけを終了し、フック等の同じ実行ファイルや子プロセスへは波及させません。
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

    private bool IsServerProcessAlive(int processId)
    {
        using var process = OpenServerProcess(processId);
        return process is not null;
    }

    /// <summary>
    /// 強制終了の対象を返します。サーバーが公開したプロセスIDがあれば、そのプロセスだけを対象にします。
    /// 公開しない旧版のサーバーが動いている場合だけ、同じパスの全プロセスを対象にします。
    /// </summary>
    private List<Process> FindServerProcesses(int? processId)
    {
        if (processId is { } id)
        {
            var process = OpenServerProcess(id);
            return process is null ? [] : [process];
        }
        return ServerShutdown.IsRunning(serverPath) ? FindProcesses() : [];
    }

    /// <summary>指定IDのプロセスが動いていて、このインストール先の実行ファイルであれば返します。</summary>
    private Process? OpenServerProcess(int processId)
    {
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return null; }
        try
        {
            if (!process.HasExited && MatchesPath(process.MainModule?.FileName, serverPath)) return process;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            logger.LogDebug(exception, "[Tray] Could not inspect the published server process.");
        }
        process.Dispose();
        return null;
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
