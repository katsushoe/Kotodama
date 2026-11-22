using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Kotodama.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kotodama.Tests;

public sealed class StartupUpdateTests
{
    [Fact]
    public async Task Download_WhenReleaseIsNotNewer_DoesNotDownloadInstaller()
    {
        using var handler = new FakeHandler(Release("v0.22.0"), "unused", []);
        using var client = new HttpClient(handler);

        var installer = await StartupUpdate.DownloadAsync(client, new Version(0, 22, 0), NullLogger.Instance, CancellationToken.None);

        installer.Should().BeNull();
        handler.Requests.Should().Be(1);
    }

    [Fact]
    public async Task Download_WhenHashMatches_StagesExactInstaller()
    {
        byte[] payload = [1, 2, 3, 4];
        var sums = $"{Convert.ToHexString(SHA256.HashData(payload))}  Kotodama-0.23.0-user-x64.msi\n";
        using var handler = new FakeHandler(Release("v0.23.0"), sums, payload);
        using var client = new HttpClient(handler);
        string? installer = null;
        try
        {
            installer = await StartupUpdate.DownloadAsync(client, new Version(0, 22, 0), NullLogger.Instance, CancellationToken.None);
            installer.Should().NotBeNull();
            (await File.ReadAllBytesAsync(installer!)).Should().Equal(payload);
        }
        finally
        {
            if (installer is not null) Directory.Delete(Path.GetDirectoryName(installer)!, true);
        }
    }

    [Fact]
    public async Task Download_WhenHashDoesNotMatch_RejectsInstaller()
    {
        using var handler = new FakeHandler(Release("v0.23.0"), $"{new string('0', 64)}  Kotodama-0.23.0-user-x64.msi\n", [1, 2, 3]);
        using var client = new HttpClient(handler);

        var act = () => StartupUpdate.DownloadAsync(client, new Version(0, 22, 0), NullLogger.Instance, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*checksum mismatch*");
    }

    [Fact]
    public async Task Download_WhenAssetUrlUsesAnotherHost_RejectsRelease()
    {
        using var handler = new FakeHandler(Release("v0.23.0").Replace("https://github.com/", "https://example.com/"), "", []);
        using var client = new HttpClient(handler);

        var act = () => StartupUpdate.DownloadAsync(client, new Version(0, 22, 0), NullLogger.Instance, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*asset URL*");
    }

    private static string Release(string tag) => $$"""
        { "tag_name": "{{tag}}", "draft": false, "prerelease": false, "assets": [
          { "name": "Kotodama-{{tag[1..]}}-user-x64.msi", "browser_download_url": "https://github.com/katsushoe/Kotodama/releases/download/{{tag}}/Kotodama-{{tag[1..]}}-user-x64.msi" },
          { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/katsushoe/Kotodama/releases/download/{{tag}}/SHA256SUMS.txt" }
        ] }
        """;

    private sealed class FakeHandler(string release, string sums, byte[] payload) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            HttpContent content = request.RequestUri!.Host == "api.github.com"
                ? new StringContent(release, Encoding.UTF8, "application/json")
                : request.RequestUri.AbsolutePath.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal)
                    ? new StringContent(sums, Encoding.UTF8)
                    : new ByteArrayContent(payload);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
