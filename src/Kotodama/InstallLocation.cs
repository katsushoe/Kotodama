using Microsoft.Win32;

namespace Kotodama;

/// <summary>MSIが記録したインストール先を解決します。記録がない場合は従来の既定インストール先を使います。</summary>
internal static class InstallLocation
{
    internal const string RegistryKeyPath = @"Software\Akatsukisoft\Kotodama";
    internal const string RegistryValueName = "InstallDirectory";
    internal const string DefaultDirectory = @"C:\Kotodama";

    /// <summary>現在の利用者に記録されたインストール先です。</summary>
    internal static string Directory => Resolve(ReadRegistered());

    internal static string Resolve(string? registered)
    {
        if (registered is null) return DefaultDirectory;
        if (string.IsNullOrWhiteSpace(registered) || !Path.IsPathFullyQualified(registered))
            throw new InvalidOperationException("Registered Kotodama installation directory must be an absolute path.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(registered));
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
