using Microsoft.Win32;

namespace Kotodama;

/// <summary>MSIが記録したインストール先を解決します。記録がない場合は実行中のプログラムの配置から判断し、判断できなければ従来の既定インストール先を使います。</summary>
internal static class InstallLocation
{
    internal const string RegistryKeyPath = @"Software\Akatsukisoft\Kotodama";
    internal const string RegistryValueName = "InstallDirectory";
    internal const string DefaultDirectory = @"C:\Kotodama";

    /// <summary>設定・データ・ログを置くインストール先です。</summary>
    internal static string Directory => Resolve(ReadRegistered(), AppContext.BaseDirectory);

    /// <summary>
    /// 自動更新の対象にするインストール先です。記録がないときにMSIを実行すると既定の場所へ導入されるため、
    /// プログラムの配置からの判断は使いません。
    /// </summary>
    internal static string UpdateDirectory => Resolve(ReadRegistered(), programDirectory: null);

    /// <summary>
    /// 記録された場所を優先します。Windowsが一時プロファイルでサインインさせた場合などHKCUに記録がないときは、
    /// プログラムが <c>&lt;インストール先&gt;\bin</c> にあり、設定ファイルがそろっていればその場所を使います。
    /// </summary>
    internal static string Resolve(string? registered, string? programDirectory)
    {
        if (registered is null) return FindFromProgram(programDirectory) ?? DefaultDirectory;
        if (string.IsNullOrWhiteSpace(registered) || !Path.IsPathFullyQualified(registered))
            throw new InvalidOperationException("Registered Kotodama installation directory must be an absolute path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(registered));
    }

    private static string? FindFromProgram(string? programDirectory)
    {
        if (string.IsNullOrEmpty(programDirectory)) return null;
        var bin = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(programDirectory)));
        if (bin.Parent is null || !string.Equals(bin.Name, "bin", StringComparison.OrdinalIgnoreCase)) return null;
        return File.Exists(Path.Combine(bin.Parent.FullName, "config", "kotodama.json")) ? bin.Parent.FullName : null;
    }

    private static string? ReadRegistered()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var product = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
        var value = product?.GetValue(RegistryValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value switch
        {
            null => null,
            string path => path,
            _ => throw new InvalidOperationException("Registered Kotodama installation directory must be a string."),
        };
    }
}
