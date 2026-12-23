using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Kotodama;

/// <summary>トレイをログオン時に起動するタスクを、現在の利用者のタスクスケジューラへ登録します。Explorerが処理するHKCU Runと違い、Explorerの異常終了に影響されません。</summary>
internal static class LogonTask
{
    internal const string TrayFileName = "Kotodama.Tray.exe";
    private const string StartupApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string RunValueName = "Kotodama";

    /// <summary>タスク名はPC全体で共有されるため、利用者のSIDで区別します。</summary>
    internal static string GetTaskName(string userSid) => $"Kotodama Tray {userSid}";

    /// <summary>タスクを登録します。既存のタスクは新しいパスで置き換え、利用者が無効にしていた場合は無効のままにします。</summary>
    internal static async Task RegisterAsync(string baseDirectory, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) return;
        var trayPath = Path.Combine(baseDirectory, TrayFileName);
        if (!File.Exists(trayPath)) throw new FileNotFoundException($"{TrayFileName} was not found.", trayPath);

        var userSid = GetCurrentUserSid();
        var taskName = GetTaskName(userSid);
        var existing = await RunAsync(["/Query", "/TN", taskName, "/XML"], cancellationToken);
        var enabled = existing.ExitCode == 0 ? !IsDisabled(existing.Output) : !IsRunEntryDisabled(ReadStartupApproved());

        var definitionPath = Path.Combine(Path.GetTempPath(), $"kotodama-logon-task-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(definitionPath, CreateDefinition(trayPath, userSid, enabled), Encoding.Unicode, cancellationToken);
            var created = await RunAsync(["/Create", "/TN", taskName, "/XML", definitionPath, "/F"], cancellationToken);
            if (created.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"The logon task could not be registered (schtasks exit code {created.ExitCode}): {created.Error.Trim()}");
            }
        }
        finally
        {
            File.Delete(definitionPath);
        }
    }

    /// <summary>タスクを削除します。存在しない場合は何もしません。</summary>
    internal static async Task UnregisterAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) return;
        await RunAsync(["/Delete", "/TN", GetTaskName(GetCurrentUserSid()), "/F"], cancellationToken);
    }

    internal static string CreateDefinition(string trayPath, string userSid, bool enabled)
    {
        var ns = XNamespace.Get("http://schemas.microsoft.com/windows/2004/02/mit/task");
        var root = new XElement(ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(ns + "RegistrationInfo",
                new XElement(ns + "Description", "Starts the Kotodama tray application when the user signs in.")),
            new XElement(ns + "Triggers",
                new XElement(ns + "LogonTrigger",
                    new XElement(ns + "Enabled", true),
                    new XElement(ns + "UserId", userSid))),
            new XElement(ns + "Principals",
                new XElement(ns + "Principal",
                    new XAttribute("id", "Author"),
                    new XElement(ns + "UserId", userSid),
                    new XElement(ns + "LogonType", "InteractiveToken"),
                    new XElement(ns + "RunLevel", "LeastPrivilege"))),
            // 常駐アプリのため、既定の実行時間制限（72時間）・電源条件・低い優先度を使いません。
            new XElement(ns + "Settings",
                new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(ns + "DisallowStartIfOnBatteries", false),
                new XElement(ns + "StopIfGoingOnBatteries", false),
                new XElement(ns + "IdleSettings",
                    new XElement(ns + "StopOnIdleEnd", false),
                    new XElement(ns + "RestartOnIdle", false)),
                new XElement(ns + "Enabled", enabled),
                new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                new XElement(ns + "Priority", 5)),
            new XElement(ns + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(ns + "Exec",
                    new XElement(ns + "Command", trayPath),
                    new XElement(ns + "WorkingDirectory", Path.GetDirectoryName(trayPath)))));
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" + Environment.NewLine + root;
    }

    /// <summary>タスク自体またはトリガーが無効かを、schtasksが出力した定義から判定します。</summary>
    internal static bool IsDisabled(string definition) =>
        definition.Contains("<Enabled>false</Enabled>", StringComparison.OrdinalIgnoreCase);

    /// <summary>旧版のHKCU Runの登録を、利用者がタスクマネージャーなどで無効にしていたかを判定します（先頭バイトが奇数なら無効）。</summary>
    internal static bool IsRunEntryDisabled(byte[]? startupApproved) =>
        startupApproved is { Length: > 0 } && (startupApproved[0] & 1) == 1;

    private static byte[]? ReadStartupApproved()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var key = Registry.CurrentUser.OpenSubKey(StartupApprovedKeyPath);
        return key?.GetValue(RunValueName) as byte[];
    }

    private static string GetCurrentUserSid()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new InvalidOperationException("The current user has no SID.");
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("schtasks.exe could not be started.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await outputTask, await errorTask);
    }
}
