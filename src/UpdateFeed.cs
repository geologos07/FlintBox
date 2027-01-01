// SPDX-License-Identifier: MPL-2.0
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace FlintBox;

internal sealed partial class UpdateCenter
{
    private const string GitHubApi = "https://api.github.com/repos/geologos07/FlintBox/releases";
    private const string GitHubAssets = "https://github.com/geologos07/FlintBox/releases/download/";
    private const int GitHubListSize = 30;
    private const int GitHubMetadataLimit = 5 * 1024 * 1024;
    private const int AutoSignatureLimit = 128;
    private sealed record FeedResult(Release? Release, string? Folder);
    private sealed record FeedAsset(Uri Url, long Size);

    private static FeedResult ReadFeed(bool prerelease, bool download, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var assembly = typeof(UpdateCenter).Assembly.GetName().Version!;
        var current = new Version(assembly.Major, assembly.Minor, assembly.Build);


        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        using var discovery = CancellationTokenSource.CreateLinkedTokenSource(token);
        discovery.CancelAfter(TimeSpan.FromMinutes(1));
        using var latest = ReadGitHubRelease(http, new(GitHubApi + "/latest"), true, discovery.Token);
        using var recent = prerelease
            ? ReadGitHubRelease(http, new(GitHubApi + $"?per_page={GitHubListSize}"), false, discovery.Token)
            : null;
        var selected = SelectGitHubRelease(latest?.RootElement, recent?.RootElement, current);
        if (selected is null) return new(null, null);

        var (entry, version) = selected.Value;
        string manifestName = $"update-{AutoMode}.json";
        string signatureName = $"update-{AutoMode}.sig";
        var manifestAsset = GetFeedAsset(entry, version, manifestName, ManifestLimit);
        var signatureAsset = GetFeedAsset(entry, version, signatureName, AutoSignatureLimit);
        var packageAsset = GetFeedAsset(entry, version, PackageName(version), PackageLimit);
        byte[] manifest = ReadGitHubAsset(http, manifestAsset, discovery.Token);
        byte[] signature = ReadGitHubAsset(http, signatureAsset, discovery.Token);
        var release = VerifyAutoManifest(manifest, signature);
        if (ParseVersion(release.Version) != version || release.PackageBytes != packageAsset.Size)
            throw new InvalidDataException("Release metadata differs from the signed manifest.");
        if (!download) return new(release, null);

        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
        transfer.CancelAfter(TimeSpan.FromMinutes(15));
        var folder = StoreFeedBundle(release, manifest, signature, output =>
        {
            using var response = OpenGitHubAsset(http, packageAsset, transfer.Token);
            using var stream = response.Content.ReadAsStream(transfer.Token);
            CopyFeedPackage(stream, output, release, transfer.Token);
        }, transfer.Token);
        return new(release, folder);
    }

    private static string PackageName(Version version)
    {
        string suffix = AutoMode == "offline" ? "-offline" : "";
        return $"FlintBox-{version}-{AutoEdition}-win-x64{suffix}.zip";
    }

    private static string StoreFeedBundle(Release release, byte[] manifest, byte[] signature,
        Action<FileStream> writePackage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string downloads = SafePath(Path.Combine(AutoRoot, "Downloads"));
        Directory.CreateDirectory(downloads);
        string target = SafePath(Path.Combine(downloads, $"FlintBox-{release.Version}-{Guid.NewGuid():N}"));
        StoreBundle(target, manifest, signature, release.PackageBytes, writePackage, token,
            stage => VerifyAutoBundle(stage, token));
        return target;
    }

    private static void CopyFeedPackage(Stream stream, Stream output, Release release, CancellationToken token)
    {
        using var cancel = token.Register(stream.Dispose);
        try
        {
            if (!Matches(release.PackageSha256, CopyHash(stream, output, release.PackageBytes, token)))
                throw new InvalidDataException("Package hash differs from the signed manifest.");
            token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is (IOException or ObjectDisposedException))
        {
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static JsonDocument? ReadGitHubRelease(HttpClient http, Uri url, bool allowMissing, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("FlintBox-Updates/1.0");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = http.Send(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
        return JsonDocument.Parse(ReadFeedBody(response, GitHubMetadataLimit, token));
    }

    private static (JsonElement Entry, Version Version)? SelectGitHubRelease(JsonElement? latest, JsonElement? recent, Version current)
    {
        (JsonElement Entry, Version Version)? selected = null;
        void Consider(JsonElement entry, bool prerelease)
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("draft", out var draft) || draft.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !entry.TryGetProperty("prerelease", out var preview) || preview.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !entry.TryGetProperty("tag_name", out var tagName) || tagName.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Invalid GitHub release metadata.");
            string? tag = tagName.GetString();
            if (draft.GetBoolean() || preview.GetBoolean() != prerelease ||
                tag is null || !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var version) ||
                version.Build < 0 || version.Revision >= 0 || tag != $"v{version}" || version <= current)
                return;
            if (selected is null || version > selected.Value.Version)
                selected = (entry, version);
        }

        if (latest is { } stable) Consider(stable, false);
        if (recent is { } previews)
        {
            if (previews.ValueKind != JsonValueKind.Array || previews.GetArrayLength() > GitHubListSize)
                throw new InvalidDataException("Invalid GitHub release list.");
            foreach (var entry in previews.EnumerateArray()) Consider(entry, true);
        }
        return selected;
    }

    private static FeedAsset GetFeedAsset(JsonElement release, Version version, string name, long limit)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid GitHub asset list.");
        var url = new Uri($"{GitHubAssets}v{version}/{name}");
        FeedAsset? result = null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("name", out var candidate) ||
                candidate.ValueKind != JsonValueKind.String || !candidate.ValueEquals(name))
                continue;
            if (result is not null ||
                !asset.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String || !state.ValueEquals("uploaded") ||
                !asset.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt64(out long bytes) || bytes <= 0 || bytes > limit ||
                !asset.TryGetProperty("browser_download_url", out var address) || address.ValueKind != JsonValueKind.String ||
                !address.ValueEquals(url.AbsoluteUri))
                throw new InvalidDataException("Invalid GitHub asset metadata.");
            result = new(url, bytes);
        }
        return result ?? throw new InvalidDataException("The selected release has no update asset.");
    }

    private static HttpResponseMessage OpenGitHubAsset(HttpClient http, FeedAsset asset, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, asset.Url);
        request.Headers.UserAgent.ParseAdd("FlintBox-Updates/1.0");
        var initial = http.Send(request, HttpCompletionOption.ResponseHeadersRead, token);
        var response = initial;
        if (initial.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect)
        {
            using (initial)
            {
                var location = initial.Headers.Location;
                if (!IsGitHubCdnRedirect(location))
                    throw new InvalidDataException("Unexpected GitHub asset redirect.");
                using var redirected = new HttpRequestMessage(HttpMethod.Get, location);
                response = http.Send(redirected, HttpCompletionOption.ResponseHeadersRead, token);
            }
        }
        if (response.StatusCode == HttpStatusCode.OK &&
            (response.Content.Headers.ContentLength is not long length || length == asset.Size))
            return response;
        response.Dispose();
        throw new InvalidDataException("GitHub update asset is unavailable or has an invalid length.");
    }

    private static bool IsGitHubCdnRedirect(Uri? url)
    {
        if (url is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0, Fragment.Length: 0 } ||
            url.IdnHost is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com") ||
            string.IsNullOrEmpty(url.Query))
            return false;
        return url.AbsolutePath.StartsWith("/github-production-release-asset/", StringComparison.Ordinal) ||
            url.AbsolutePath.StartsWith("/github-production-release-asset-2e65be/", StringComparison.Ordinal);
    }

    private static byte[] ReadGitHubAsset(HttpClient http, FeedAsset asset, CancellationToken token)
    {
        using var response = OpenGitHubAsset(http, asset, token);
        byte[] bytes = ReadFeedBody(response, checked((int)asset.Size), token);
        return bytes.Length == asset.Size ? bytes : throw new InvalidDataException("Invalid GitHub asset length.");
    }

    private static byte[] ReadFeedBody(HttpResponseMessage response, int maximum, CancellationToken token)
    {
        long? expected = response.Content.Headers.ContentLength;
        if (response.StatusCode != HttpStatusCode.OK || expected is <= 0 || expected > maximum)
            throw new InvalidDataException("Update source is unavailable or has an invalid response length.");
        using var stream = response.Content.ReadAsStream(token);
        var buffer = new byte[maximum + 1];
        int length = stream.ReadAtLeastAsync(buffer, buffer.Length, false, token).AsTask().GetAwaiter().GetResult();
        if (length == 0 || length > maximum || expected is long size && length != size)
            throw new InvalidDataException("Invalid update response length.");
        return buffer[..length];
    }

    internal static void CheckFeedOffline()
    {
        using var older = JsonDocument.Parse("""{"tag_name":"v1.10.0","draft":false,"prerelease":false,"assets":[]}""");
        using var latest = JsonDocument.Parse("""{"tag_name":"v2.1.0","draft":false,"prerelease":false}""");
        using var recent = JsonDocument.Parse("""
            [{"tag_name":"v2.2.0","draft":false,"prerelease":true},
             {"tag_name":"v9.0.0","draft":true,"prerelease":true},
             {"tag_name":"v9.0.0-rc1","draft":false,"prerelease":true}]
            """);
        var current = new Version(2, 0, 0);
        if (SelectGitHubRelease(older.RootElement, null, current) is not null ||
            SelectGitHubRelease(latest.RootElement, null, current)?.Version != new Version(2, 1, 0) ||
            SelectGitHubRelease(latest.RootElement, recent.RootElement, current)?.Version != new Version(2, 2, 0))
            throw new InvalidOperationException("GitHub update version selection failed.");

        const string fixtureName = "update-portable.json";
        const string fixtureUrl = GitHubAssets + "v2.1.0/" + fixtureName;
        using var assetMetadata = JsonDocument.Parse($$"""
            {"assets":[{"name":"{{fixtureName}}","state":"uploaded","size":3,"browser_download_url":"{{fixtureUrl}}"}]}
            """);
        var fixtureVersion = new Version(2, 1, 0);
        var asset = GetFeedAsset(assetMetadata.RootElement, fixtureVersion, fixtureName, 3);
        if (asset.Url.AbsoluteUri != fixtureUrl || asset.Size != 3)
            throw new InvalidOperationException("GitHub update asset metadata was not read.");
        Reject(() => GetFeedAsset(assetMetadata.RootElement, fixtureVersion, fixtureName, 2));
        using var wrongRepository = JsonDocument.Parse($$"""
            {"assets":[{"name":"{{fixtureName}}","state":"uploaded","size":3,"browser_download_url":"https://github.com/geologos07/FlintBox/fake/releases/download/v2.1.0/{{fixtureName}}"}]}
            """);
        Reject(() => GetFeedAsset(wrongRepository.RootElement, fixtureVersion, fixtureName, 3));
        var signed = new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/1/key?sig=fixture");
        using var good = new HttpClient(new FeedFixture(request =>
        {
            if (request.RequestUri == asset.Url)
                return new(HttpStatusCode.Found) { Headers = { Location = signed } };
            if (request.RequestUri != signed || request.Headers.Any())
                throw new InvalidOperationException("GitHub redirect forwarded request headers.");
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent("abc"u8.ToArray()) };
        }));
        if (!ReadGitHubAsset(good, asset, default).AsSpan().SequenceEqual("abc"u8))
            throw new InvalidOperationException("GitHub asset response was not read.");

        foreach (string target in new[]
        {
            new UriBuilder(signed){Scheme=Uri.UriSchemeHttp,Port=-1}.Uri.AbsoluteUri,
            "https://release-assets.githubusercontent.com.evil.example/github-production-release-asset/1/key?sig=fixture",
            new UriBuilder(signed){UserName="fixture"}.Uri.AbsoluteUri,
            new UriBuilder(signed){Port=9443}.Uri.AbsoluteUri,
            new UriBuilder(signed){Path="/unexpected"}.Uri.AbsoluteUri,
            "/github-production-release-asset/1/key?sig=fixture"
        })
        {
            using var bad = new HttpClient(new FeedFixture(request =>
            {
                if (request.RequestUri != asset.Url)
                    throw new InvalidOperationException("Unexpected redirect followed.");
                return new(HttpStatusCode.Found) { Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) } };
            }));
            Reject(() => ReadGitHubAsset(bad, asset, default));
        }

        using var tooLarge = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3, 4])
        };
        Reject(() => ReadFeedBody(tooLarge, 3, default));
        using var throttled = new HttpClient(new FeedFixture(_ => new(HttpStatusCode.TooManyRequests)));
        Reject(() => ReadGitHubAsset(throttled, asset, default));
        using var repeated = new HttpClient(new FeedFixture(request =>
            new(HttpStatusCode.Found) { Headers = { Location = request.RequestUri == asset.Url ? signed : asset.Url } }));
        Reject(() => ReadGitHubAsset(repeated, asset, default));

        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Unexpected GitHub update response was accepted.");
        }
    }

    private sealed class FeedFixture(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return respond(request);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(Send(request, token));
    }
}
