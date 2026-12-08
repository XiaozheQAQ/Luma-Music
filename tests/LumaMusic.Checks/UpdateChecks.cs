using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using winuitest.Services;

internal static class UpdateChecks
{
    private const string Name = "LumaMusic_1.0.11_x64.msi";
    private const string Releases = "https://github.com/XiaozheQAQ/Luma-Music/releases/";
    private static readonly byte[] Payload = "offline test MSI payload"u8.ToArray();
    private static readonly string Hash = Convert.ToHexString(SHA256.HashData(Payload));
    private static readonly Version Current = new(1, 0, 9);

    internal static async Task RunAsync()
    {
        Require(UpdateService.ParseVersion("v1.0.11") > Current, "numeric version order");
        Require(UpdateService.ParseVersion("1.0.9") == Current, "unprefixed version");
        foreach (var tag in new[] { "v1.0", "v01.0.11", " v1.0.11", "v1.0.11\n", "v1.0.11.0", "v1.0.11-beta", "1.0.11+meta", "256.0.0", "1.0.65536" })
            Require(UpdateService.ParseVersion(tag) is null, "invalid version " + tag);

        var msi = Asset(Name, Payload.Length, "sha256:" + Hash);
        Require(await CheckAsync(Release([msi], draft: true)) is null, "draft ignored");
        Require(await CheckAsync(Release([msi], prerelease: true)) is null, "prerelease ignored");
        Require(await CheckAsync(Release([], tag: "v1.0.9")) is { Installer: null, InstallerError: null }, "equal version");
        Require(await CheckAsync(Release([], tag: "v1.0.8")) is { Installer: null, InstallerError: null }, "older release");
        await FailsAsync<UpdateException>(() => CheckAsync(Release([], tag: "v1.0.11-pre")));
        await FailsAsync<JsonException>(() => CheckAsync("<html>"));
        Require((await CheckAsync(Release([
            Asset("LumaMusic_1.0.11_arm64.msi", Payload.Length),
            Asset("LumaMusic_1.0.10_x64.msi", Payload.Length),
            Asset(Name.ToUpperInvariant(), Payload.Length)
        ]))) is { Installer: null, InstallerError: not null }, "exact asset required");
        Require((await CheckAsync(Release([msi, msi]))) is { Installer: null, InstallerError: not null }, "duplicate MSI");
        Require((await CheckAsync(Release([Asset(Name, Payload.Length)]))) is { Installer: null, InstallerError: not null }, "missing checksum");
        Require((await CheckAsync(Release([Asset(Name, Payload.Length, "sha256:bad")]))) is { Installer: null, InstallerError: not null }, "invalid digest");
        var badUrl = new { name = Name, size = Payload.Length, digest = "sha256:" + Hash, browser_download_url = "https://example.com/update.msi" };
        Require((await CheckAsync(Release([badUrl]))) is { Installer: null, InstallerError: not null }, "asset URL rejected");

        var checksums = $"{Hash} *{Name}\r\n";
        var checksumAsset = Asset("SHA256SUMS.txt", Encoding.UTF8.GetByteCount(checksums));
        var fallback = await CheckAsync(Release([Asset(Name, Payload.Length), checksumAsset]), checksums);
        Require(fallback?.Installer?.Sha256.SequenceEqual(SHA256.HashData(Payload)) == true, "checksum fallback");
        Require(UpdateService.ReadChecksum($"{Hash}  {Name}\n", Name).SequenceEqual(SHA256.HashData(Payload)), "packager checksum format");
        await FailsAsync<UpdateException>(() => Task.FromResult(UpdateService.ReadChecksum($"{Hash} *other.msi", Name)));
        await FailsAsync<UpdateException>(() => Task.FromResult(UpdateService.ReadChecksum(checksums + checksums, Name)));

        var release = await CheckAsync(Release([msi, checksumAsset]));
        Require(release is { Notes: "Release notes", Installer: not null }, "digest preferred and notes preserved");
        var asset = release!.Installer!;
        var folder = Path.Combine(Path.GetTempPath(), "LumaUpdateChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "test.msi");
        try
        {
            using var http = new HttpClient(new Stub((request, _) =>
            {
                Require(request.RequestUri == asset.Url, "exact download URL");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) });
            }));
            var service = new UpdateService(http);
            await service.DownloadAsync(asset, path, default);
            Require(File.ReadAllBytes(path).SequenceEqual(Payload), "verified download");
            await FailsAsync<IOException>(() => service.DownloadAsync(asset, path, default));
            Require(File.Exists(path), "existing file preserved");
            File.Delete(path);
            await FailsAsync<UpdateException>(() => service.DownloadAsync(asset with { Sha256 = new byte[32] }, path, default));
            await FailsAsync<UpdateException>(() => service.DownloadAsync(asset with { Size = asset.Size - 1 }, path, default));
            Require(!File.Exists(path), "invalid downloads cleaned up");

            using var cancellation = new CancellationTokenSource();
            using var blocked = new HttpClient(new Stub((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new InterruptedDownload(cancellation))
                })));
            await FailsAsync<OperationCanceledException>(() => new UpdateService(blocked).DownloadAsync(asset, path, cancellation.Token));
            Require(!File.Exists(path), "cancelled download cleaned up");

            using var badRedirect = new HttpClient(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("http://release-assets.githubusercontent.com/bad") }
            })));
            await FailsAsync<UpdateException>(() => new UpdateService(badRedirect).DownloadAsync(asset, path, default));
            using var limited = new HttpClient(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden))));
            await FailsAsync<HttpRequestException>(() => new UpdateService(limited).CheckAsync(Current, default));
            using var offline = new HttpClient(new Stub((_, _) => throw new HttpRequestException("offline")));
            await FailsAsync<HttpRequestException>(() => new UpdateService(offline).CheckAsync(Current, default));

            var now = DateTimeOffset.UtcNow;
            var library = new LibraryStore(folder);
            Require(library.AutomaticallyCheckForUpdates, "automatic checks default on");
            library.AutomaticallyCheckForUpdates = false;
            Require(!new LibraryStore(folder).AutomaticallyCheckForUpdates, "automatic check preference persists");
            Require(await library.RecordUpdateCheckAsync(true, now, default), "first automatic check");
            Require(!await new LibraryStore(folder).RecordUpdateCheckAsync(true, now.AddHours(23), default), "persisted throttle");
            Require(await library.RecordUpdateCheckAsync(false, now.AddHours(23), default), "manual bypasses throttle");
            Require(await library.RecordUpdateCheckAsync(true, now.AddHours(47), default), "automatic check after 24 hours");
        }
        finally { Directory.Delete(folder, recursive: true); }
        Console.WriteLine("OK update metadata, verification, cancellation, and startup throttle");
    }

    private static object Asset(string name, int size, string? digest = null) =>
        new { name, size, digest, browser_download_url = Releases + "download/v1.0.11/" + name };

    private static string Release(object[] assets, bool draft = false, bool prerelease = false, string tag = "v1.0.11") =>
        JsonSerializer.Serialize(new { draft, prerelease, tag_name = tag, html_url = Releases + "tag/" + tag, body = "Release notes", assets });

    private static async Task<UpdateRelease?> CheckAsync(string json, string? checksums = null)
    {
        using var http = new HttpClient(new Stub((request, _) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            var text = url switch
            {
                "https://api.github.com/repos/XiaozheQAQ/Luma-Music/releases/latest" => json,
                Releases + "download/v1.0.11/SHA256SUMS.txt" when checksums is not null => checksums,
                _ => throw new InvalidOperationException("Unexpected request: " + url)
            };
            Require(request.Headers.UserAgent.Count > 0 && request.Method == HttpMethod.Get, "GitHub request headers");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text) });
        }));
        return await new UpdateService(http).CheckAsync(Current, default);
    }

    private static async Task FailsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static void Require(bool valid, string what)
    {
        if (!valid) throw new InvalidOperationException("Update check failed: " + what);
    }

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class InterruptedDownload(CancellationTokenSource cancellation) : MemoryStream(Payload)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return base.ReadAsync(buffer[..5], cancellationToken);
            cancellation.Cancel();
            return ValueTask.FromCanceled<int>(cancellationToken);
        }
    }
}
