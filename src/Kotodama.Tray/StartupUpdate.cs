using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kotodama.Tray;

/// <summary>Finds and stages a newer installer from the official release.</summary>
internal static class StartupUpdate
{
    private static readonly Uri ReleaseApi = new("https://api.github.com/repos/katsushoe/Kotodama/releases/latest");
    private const long MaxInstallerBytes = 256L * 1024 * 1024;

    internal static async Task<string?> DownloadAsync(ILogger logger, CancellationToken cancellationToken)
    {
        var installDirectory = Path.GetFullPath(Path.Combine(InstallLocation.UpdateDirectory, "bin")).TrimEnd(Path.DirectorySeparatorChar);
        if (!string.Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar), installDirectory, StringComparison.OrdinalIgnoreCase))
            return null;

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Kotodama-Updater/1.0");
        return await DownloadAsync(client, Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0), logger, cancellationToken);
    }

    internal static async Task<string?> DownloadAsync(HttpClient client, Version current, ILogger logger, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(ReleaseApi, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var jsonBytes = await ReadBoundedAsync(response.Content, 1024 * 1024, cancellationToken);
        using var json = JsonDocument.Parse(jsonBytes);
        var root = json.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var latest) || latest.Build < 0 || latest.Revision >= 0) return null;
        if (latest.CompareTo(new Version(current.Major, current.Minor, Math.Max(current.Build, 0))) <= 0) return null;
        var name = $"Kotodama-{tag[1..]}-user-x64.msi";
        Uri? installerUrl = null;
        Uri? checksumsUrl = null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var assetName = asset.GetProperty("name").GetString();
            if (assetName != name && assetName != "SHA256SUMS.txt") continue;
            var raw = asset.GetProperty("browser_download_url").GetString();
            var expectedPath = $"/katsushoe/Kotodama/releases/download/{tag}/{assetName}";
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) || uri.AbsolutePath != expectedPath ||
                !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidDataException("Unexpected release asset URL.");
            if (assetName == name)
            {
                if (installerUrl is not null) throw new InvalidDataException("Duplicate installer asset.");
                installerUrl = uri;
            }
            else
            {
                if (checksumsUrl is not null) throw new InvalidDataException("Duplicate checksum asset.");
                checksumsUrl = uri;
            }
        }
        if (installerUrl is null || checksumsUrl is null) return null;
        using var sumsResponse = await client.GetAsync(checksumsUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        sumsResponse.EnsureSuccessStatusCode();
        var sums = System.Text.Encoding.UTF8.GetString(await ReadBoundedAsync(sumsResponse.Content, 65536, cancellationToken));
        var matches = sums.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.EndsWith("  " + name, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1 || matches[0].Length != 66 + name.Length || !matches[0][..64].All(Uri.IsHexDigit))
            throw new InvalidDataException("Installer checksum is missing or ambiguous.");
        var expected = matches[0][..64];
        var folder = Path.Combine(Path.GetTempPath(), "Kotodama-Update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var installer = Path.Combine(folder, name);
        try
        {
            using var download = await client.GetAsync(installerUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            download.EnsureSuccessStatusCode();
            if (download.Content.Headers.ContentLength > MaxInstallerBytes) throw new InvalidDataException("Installer too large.");
            await using var source = await download.Content.ReadAsStreamAsync(cancellationToken);
            await using (var destination = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long total = 0;
                int count;
                while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += count;
                    if (total > MaxInstallerBytes) throw new InvalidDataException("Installer too large.");
                    await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                }
            }
            await using var file = File.OpenRead(installer);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Installer checksum mismatch.");
            logger.LogInformation("[Update] Staged release {Version}.", latest);
            return installer;
        }
        catch
        {
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maximum, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maximum) throw new InvalidDataException("Update metadata too large.");
        await using var input = await content.ReadAsStreamAsync(cancellationToken);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (output.Length + read > maximum) throw new InvalidDataException("Update metadata too large.");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    /// <summary>
    /// トレイ停止を待ってMSIを無人実行し、MSIの終了後に結果にかかわらずトレイを再起動する更新スクリプト。
    /// 10分を超えたMSIは記録を残して待ち続け、4時間を超えた場合だけ、適用途中のファイルで起動しないよう再起動を見送ります。
    /// </summary>
    internal const string InstallScript = """
        param([int]$OwnerId, [string]$Installer, [string]$Tray, [string]$Log)
        $ErrorActionPreference = 'Stop'
        $restart = $true
        try {
            Wait-Process -Id $OwnerId -Timeout 60 -ErrorAction SilentlyContinue
            if (Get-Process -Id $OwnerId -ErrorAction SilentlyContinue) { throw 'Tray did not stop.' }
            $args = @('/i', ('"' + $Installer + '"'), '/qn', '/norestart', 'KOTODAMA_START_TRAY=0', 'MSIRESTARTMANAGERCONTROL=Disable', '/l*v', ('"' + $Log + '"'))
            $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList $args -PassThru -WindowStyle Hidden
            if (-not $process.WaitForExit(600000)) {
                "Installer is still running after 10 minutes; waiting for it to finish." | Out-File -LiteralPath ($Log + '.slow.txt') -Encoding utf8
                if (-not $process.WaitForExit(14400000)) { $restart = $false; throw 'Installer did not finish within 4 hours; its outcome is unknown.' }
            }
            if ($process.ExitCode -notin @(0, 3010)) { throw "Installer failed with exit code $($process.ExitCode)." }
        } catch {
            $_ | Out-File -LiteralPath ($Log + '.error.txt') -Encoding utf8
        } finally {
            if ($restart -and (Test-Path -LiteralPath $Tray)) {
                Start-Process -FilePath $Tray -ArgumentList '--skip-startup-update' -WindowStyle Hidden
            }
        }
        """;

    internal static void LaunchInstaller(string installer, string logDirectory)
    {
        var folder = Path.GetDirectoryName(installer)!;
        var script = Path.Combine(folder, "install-update.ps1");
        File.WriteAllText(script, InstallScript);
        Directory.CreateDirectory(logDirectory);
        var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                     "-OwnerId", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "-Installer", installer, "-Tray", Environment.ProcessPath!,
                     "-Log", Path.Combine(logDirectory, "update-install.log") }) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start update installer.");
    }
}
