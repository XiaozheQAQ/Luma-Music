using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace winuitest.Services;

internal sealed record UpdateRelease(Version Version, Uri Page, string Notes, UpdateAsset? Installer, string? InstallerError);
internal sealed record UpdateAsset(Uri Url, long Size, byte[] Sha256);

internal sealed class UpdateException(string message) : Exception(message);

internal sealed class UpdateService(HttpClient http)
{
    private const string Repository = "https://github.com/XiaozheQAQ/Luma-Music/releases/";
    internal static readonly Uri LatestPage = new(Repository + "latest");
    private static readonly Uri LatestApi = new("https://api.github.com/repos/XiaozheQAQ/Luma-Music/releases/latest");
    private const int MetadataLimit = 1024 * 1024;
    private const int ChecksumLimit = 64 * 1024;
    private const long InstallerLimit = 512L * 1024 * 1024;

    internal static Version? ParseVersion(string? text)
    {
        if (text is null || !Regex.IsMatch(text, @"\Av?(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z"))
            return null;
        var version = Version.Parse(text.TrimStart('v'));
        return version.Major <= 255 && version.Minor <= 255 && version.Build <= 65535 ? version : null;
    }

    internal static HttpClient CreateClient() => new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal async Task<UpdateRelease?> CheckAsync(Version current, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var token = budget.Token;
        using var response = await GetAsync(LatestApi, api: true, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var json = await ReadLimitedAsync(response, MetadataLimit, token).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString();
        var version = ParseVersion(tag) ?? throw new UpdateException("发布版本格式无效，请在 GitHub 查看发行版。");
        var page = new Uri(Repository + "tag/" + tag);
        if (root.GetProperty("html_url").GetString() != page.AbsoluteUri)
            throw new UpdateException("发行版链接无效，请在 GitHub 查看发行版。");
        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        if (notes.Length > 16000) notes = notes[..16000] + "\n…";
        if (version <= current) return new(version, page, notes, null, null);

        var name = $"LumaMusic_{version}_x64.msi";
        try
        {
            var assets = root.GetProperty("assets");
            var msi = FindAsset(assets, name) ?? throw new UpdateException("此发行版缺少匹配的 x64 MSI，请在 GitHub 查看安装包。");
            var (url, size) = ReadAsset(msi, tag!, name, InstallerLimit);
            var digest = msi.TryGetProperty("digest", out var field) ? field.GetString() : null;
            byte[] hash;
            if (digest is not null)
            {
                if (!digest.StartsWith("sha256:", StringComparison.Ordinal))
                    throw new UpdateException("安装包的 SHA-256 校验值格式无效。");
                hash = ReadHash(digest[7..]);
            }
            else
            {
                const string checksumName = "SHA256SUMS.txt";
                var sums = FindAsset(assets, checksumName) ?? throw MissingHash();
                var (checksumUrl, checksumSize) = ReadAsset(sums, tag!, checksumName, ChecksumLimit);
                using var checksums = await GetAsync(checksumUrl, api: false, token).ConfigureAwait(false);
                checksums.EnsureSuccessStatusCode();
                var bytes = await ReadLimitedAsync(checksums, ChecksumLimit, token).ConfigureAwait(false);
                if (bytes.Length != checksumSize) throw new UpdateException("SHA256SUMS.txt 下载不完整。");
                hash = ReadChecksum(Encoding.UTF8.GetString(bytes), name);
            }
            return new(version, page, notes, new(url, size, hash), null);
        }
        catch (UpdateException error) { return new(version, page, notes, null, error.Message); }
        catch (HttpRequestException) { return new(version, page, notes, null, "无法获取 SHA-256 校验值，请检查网络后重试。"); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(version, page, notes, null, "获取 SHA-256 校验值超时，请重试。");
        }
    }

    private static JsonElement? FindAsset(JsonElement assets, string name)
    {
        JsonElement? result = null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name) continue;
            if (result is not null) throw new UpdateException("发行版包含重复的安装包或校验文件。");
            result = asset;
        }
        return result;
    }

    private static (Uri Url, long Size) ReadAsset(JsonElement asset, string tag, string name, long limit)
    {
        var expected = new Uri(Repository + "download/" + tag + "/" + name);
        if (asset.GetProperty("browser_download_url").GetString() != expected.AbsoluteUri ||
            !asset.GetProperty("size").TryGetInt64(out var size) || size <= 0 || size > limit)
            throw new UpdateException("发行资产的链接或大小无效。");
        return (expected, size);
    }

    private static UpdateException MissingHash() => new("此发行版缺少安装包的 SHA-256 校验值。");

    private static byte[] ReadHash(string value)
    {
        if (value.Length != 64 || value.AsSpan().IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0)
            throw new UpdateException("安装包的 SHA-256 校验值格式无效。");
        return Convert.FromHexString(value);
    }

    internal static byte[] ReadChecksum(string text, string name)
    {
        byte[]? hash = null;
        foreach (var line in text.TrimStart('\uFEFF').Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) continue;
            var file = parts[1].TrimStart(' ', '\t');
            if (file != name && file != "*" + name) continue;
            if (hash is not null) throw new UpdateException("SHA256SUMS.txt 包含重复的安装包校验值。");
            hash = ReadHash(parts[0]);
        }
        return hash ?? throw MissingHash();
    }

    internal async Task DownloadAsync(UpdateAsset asset, string path, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromMinutes(10));
        var token = budget.Token;
        var created = false;
        try
        {
            using var response = await GetAsync(asset.Url, api: false, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != asset.Size)
                throw new UpdateException("安装包大小与发行版记录不符。");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                created = true;
                var received = await CopyLimitedAsync(source, target, asset.Size, hash, token).ConfigureAwait(false);
                if (received != asset.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), asset.Sha256))
                    throw new UpdateException("安装包不完整或 SHA-256 校验失败，请重新下载。");
            }
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            if (created) TryDelete(path);
            throw;
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, bool api, CancellationToken token)
    {
        for (var redirects = 0; redirects <= 4; redirects++)
        {
            token.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("LumaMusic-Update");
            if (api)
            {
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            }
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
            {
                var location = response.Headers.Location;
                if (api || location is null || !Uri.TryCreate(url, location, out var next) ||
                    next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0 ||
                    next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new UpdateException("GitHub 下载重定向无效。");
                url = next;
            }
        }
        throw new UpdateException("GitHub 下载重定向次数过多。");
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > limit) throw new UpdateException("GitHub 响应超过大小限制。");
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var target = new MemoryStream();
        await CopyLimitedAsync(source, target, limit, null, token).ConfigureAwait(false);
        return target.ToArray();
    }

    private static async Task<long> CopyLimitedAsync(Stream source, Stream target, long limit, IncrementalHash? hash, CancellationToken token)
    {
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            total += count;
            if (total > limit) throw new UpdateException("GitHub 响应超过大小限制。");
            hash?.AppendData(buffer, 0, count);
            await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
        }
        return total;
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
