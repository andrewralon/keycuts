using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace keycuts.Common
{
    /// <summary>
    /// The newest published release as GitHub reports it: its tag (<c>v1.2.0</c>), its page, and for automatic updates (#369, #370)
    /// its files and its notes.
    /// </summary>
    public sealed class LatestRelease
    {
        public LatestRelease(string tag, string url, IReadOnlyList<ReleaseAsset> assets = null, string notes = null)
        {
            Tag = tag ?? throw new ArgumentNullException(nameof(tag));
            Url = url ?? throw new ArgumentNullException(nameof(url));
            Assets = assets ?? Array.Empty<ReleaseAsset>();
            Notes = notes ?? string.Empty;
        }

        public string Tag { get; }

        /// <summary>The release page. Always a page of this repository (see <see cref="GitHubReleaseSource.IsReleasePage"/>).</summary>
        public string Url { get; }

        /// <summary>The attached files whose download URL is a page of this repository; any other is left out.</summary>
        public IReadOnlyList<ReleaseAsset> Assets { get; }

        /// <summary>The release notes (<c>body</c>), where <see cref="AutoUpdater.NoAutoUpdateMarker"/> stops automatic installs.</summary>
        public string Notes { get; }

        /// <summary>The file of that name, or null.</summary>
        public ReleaseAsset FindAsset(string name)
        {
            foreach (var asset in Assets)
            {
                if (string.Equals(asset.Name, name, StringComparison.Ordinal))
                {
                    return asset;
                }
            }

            return null;
        }
    }

    /// <summary>A file attached to a release: its name (<c>keycuts-setup-x64.msi</c>) and its download URL.</summary>
    public sealed class ReleaseAsset
    {
        public ReleaseAsset(string name, string url)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Url = url ?? throw new ArgumentNullException(nameof(url));
        }

        public string Name { get; }

        public string Url { get; }
    }

    /// <summary>Where the update check asks for the latest release (#171). Tests use a fake so they never touch the network.</summary>
    public interface IReleaseSource
    {
        /// <summary>
        /// Throws on any failure: <see cref="HttpRequestException"/> (network, non-success status), <see cref="OperationCanceledException"/>
        /// (timeout), <see cref="JsonException"/> or <see cref="InvalidDataException"/> (a response it can't read).
        /// </summary>
        Task<LatestRelease> GetLatestAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// Reads the latest release from the GitHub API. Unauthenticated (60 requests an hour per IP), and the request carries nothing
    /// beyond any API call: the URL, a <c>User-Agent</c> of the app name and version (GitHub rejects requests without one), and <c>Accept</c>.
    /// <c>/releases/latest</c> skips drafts and prereleases, so a prerelease never shows as an update.
    /// </summary>
    public class GitHubReleaseSource : IReleaseSource
    {
        public const string LatestReleaseApiUrl = "https://api.github.com/repos/andrewralon/keycuts/releases/latest";

        /// <summary>Opened instead of the API's <c>html_url</c> when that isn't a page of this repository.</summary>
        public const string ReleasesPageUrl = "https://github.com/andrewralon/keycuts/releases/latest";

        public const string AcceptHeader = "application/vnd.github+json";

        private const string RepositoryPathPrefix = "/andrewralon/keycuts/";

        // A release response is a few kilobytes; anything far bigger isn't one
        private const long MaxResponseBytes = 1024 * 1024;

        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

        private static readonly Lazy<HttpClient> SharedClient = new Lazy<HttpClient>(() => CreateClient(new HttpClientHandler
        {
            // Behind a proxy that wants Windows sign-in, use the user's own
            DefaultProxyCredentials = CredentialCache.DefaultCredentials
        }));

        // Null for the shared client, which is created on the first request rather than at startup
        private readonly HttpClient ownClient;

        private readonly string userAgentVersion;

        private readonly TimeSpan timeout;

        /// <param name="handler">Tests pass a fake handler. Null uses one shared client with the system proxy.</param>
        /// <param name="userAgentVersion">The version in the <c>User-Agent</c>; null uses <see cref="Runner.Version"/> in three parts.</param>
        public GitHubReleaseSource(HttpMessageHandler handler = null, string userAgentVersion = null, TimeSpan? timeout = null)
        {
            ownClient = handler == null ? null : CreateClient(handler);
            this.userAgentVersion = userAgentVersion ?? UpdateChecker.Normalize(Version.Parse(Runner.Version)).ToString(3);
            this.timeout = timeout ?? DefaultTimeout;
        }

        public string UserAgent
        {
            get { return Runner.AppName + "/" + userAgentVersion; }
        }

        public async Task<LatestRelease> GetLatestAsync(CancellationToken cancellationToken)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue(Runner.AppName, userAgentVersion));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(AcceptHeader));

            var client = ownClient ?? SharedClient.Value;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutSource.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"GitHub answered {(int)response.StatusCode}.", null, response.StatusCode);
            }

            // Parse the bytes as UTF-8 (JSON's encoding) ourselves: ReadAsStringAsync throws InvalidOperationException
            // for a Content-Type with a bogus charset, which isn't a failure the checker would expect. Bytes also skip a
            // BOM, and invalid UTF-8 is a JsonException rather than replacement characters.
            var bytes = await response.Content.ReadAsByteArrayAsync(timeoutSource.Token).ConfigureAwait(false);
            return Parse(bytes);
        }

        /// <summary>Reads <c>tag_name</c> and <c>html_url</c>. Throws <see cref="JsonException"/> or <see cref="InvalidDataException"/>.</summary>
        public static LatestRelease Parse(string json)
        {
            return Parse(Encoding.UTF8.GetBytes(json ?? string.Empty));
        }

        /// <summary>
        /// The same, from the UTF-8 bytes of a response. A leading BOM is skipped (JsonDocument skips one only when reading a
        /// stream), and invalid UTF-8 inside a string, which JsonDocument reports only from GetString as an
        /// InvalidOperationException, becomes an <see cref="InvalidDataException"/> like any other unreadable response.
        /// </summary>
        public static LatestRelease Parse(byte[] utf8Json)
        {
            var json = new ReadOnlyMemory<byte>(utf8Json ?? Array.Empty<byte>());
            if (json.Span.StartsWith(Encoding.UTF8.Preamble))
            {
                json = json.Slice(Encoding.UTF8.Preamble.Length);
            }

            try
            {
                return ParseDocument(json);
            }
            catch (InvalidOperationException e)
            {
                throw new InvalidDataException("The release isn't valid UTF-8.", e);
            }
        }

        private static LatestRelease ParseDocument(ReadOnlyMemory<byte> json)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("tag_name", out var tagElement) || tagElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(tagElement.GetString()))
            {
                throw new InvalidDataException("The release has no tag_name.");
            }

            var url = StringProperty(root, "html_url");
            var assets = new List<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsElement.EnumerateArray())
                {
                    var name = asset.ValueKind == JsonValueKind.Object ? StringProperty(asset, "name") : null;
                    var download = asset.ValueKind == JsonValueKind.Object ? StringProperty(asset, "browser_download_url") : null;
                    // Only this repository's files: the URL is downloaded and, after its checks, installed
                    if (!string.IsNullOrWhiteSpace(name) && IsReleasePage(download))
                    {
                        assets.Add(new ReleaseAsset(name, download));
                    }
                }
            }

            return new LatestRelease(tagElement.GetString().Trim(), IsReleasePage(url) ? url : ReleasesPageUrl, assets, StringProperty(root, "body"));
        }

        private static string StringProperty(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }

        /// <summary>
        /// Whether the URL is an https page of this repository on github.com. Download opens it in the browser, so anything
        /// else (another host, another repository, a file: or javascript: URL) is replaced by <see cref="ReleasesPageUrl"/>.
        /// </summary>
        public static bool IsReleasePage(string url)
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps &&
                string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
                uri.IsDefaultPort &&
                string.IsNullOrEmpty(uri.UserInfo) &&
                uri.AbsolutePath.StartsWith(RepositoryPathPrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static HttpClient CreateClient(HttpMessageHandler handler)
        {
            // The per-request timeout above is the real one; this only bounds a request that somehow outlives it
            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(30),
                MaxResponseContentBufferSize = MaxResponseBytes
            };
        }
    }
}
