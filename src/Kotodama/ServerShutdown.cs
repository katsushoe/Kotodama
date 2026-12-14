using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;

namespace Kotodama;

/// <summary>
/// インストール先ごとに独立したHTTPホストの通常停止を通知します。
/// 停止イベントと、サーバーのプロセスIDを入れた共有メモリは、サーバーとして動いている間だけ存在します。
/// 同じ実行ファイルで動くフックやコマンド（hook、call等）はどちらも作らないため、トレイはこれでサーバーだけを見分けます。
/// </summary>
internal static class ServerShutdown
{
    internal static string SignalName(string executablePath) => "Local\\Kotodama.Server." + PathHash(executablePath);

    /// <summary>サーバーのプロセスID（Int32）を入れた共有メモリの名前です。</summary>
    internal static string ProcessIdName(string executablePath) => "Local\\Kotodama.ServerProcess." + PathHash(executablePath);

    private static string PathHash(string executablePath) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(executablePath).ToUpperInvariant())));

    /// <summary>稼働中のサーバーが公開したプロセスIDを返します。サーバーが動いていない場合や公開前の版ではnullです。</summary>
    internal static int? ReadProcessId(string executablePath)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var map = MemoryMappedFile.OpenExisting(ProcessIdName(executablePath), MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, sizeof(int), MemoryMappedFileAccess.Read);
            var id = view.ReadInt32(0);
            return id > 0 ? id : null;
        }
        catch (FileNotFoundException) { return null; }
    }

    private static MemoryMappedFile? PublishProcessId(string executablePath)
    {
        try
        {
            var map = MemoryMappedFile.CreateNew(ProcessIdName(executablePath), sizeof(int));
            using (var view = map.CreateViewAccessor(0, sizeof(int))) view.Write(0, Environment.ProcessId);
            return map;
        }
        catch (IOException) { return null; }
    }

    /// <summary>このインストール先のサーバーが動いているか（停止イベントが存在するか）を返します。</summary>
    internal static bool IsRunning(string executablePath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!EventWaitHandle.TryOpenExisting(SignalName(executablePath), out var signal)) return false;
        signal.Dispose();
        return true;
    }

    internal static async Task<int> RunAsync(string[] args, KotodamaSettings settings)
    {
        if (!OperatingSystem.IsWindows()) return await KotodamaApplication.RunHttpAsync(args, settings);
        var executable = Path.Combine(AppContext.BaseDirectory, "Kotodama.exe");
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName(executable));
        // 既に別のサーバーが公開している場合（二重起動して待受に失敗する側）は上書きしません。
        using var processId = PublishProcessId(executable);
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
