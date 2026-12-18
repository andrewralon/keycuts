using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace keycuts.Common
{
    /// <summary>
    /// Downloads a release's files for <see cref="AutoUpdater"/> over https, following GitHub's redirect to its file host, with the
    /// same <c>User-Agent</c> as the update check. Files are written to a temporary name and moved into place once complete, so a
    /// broken download never looks like a whole one.
    /// </summary>
    public class UpdateDownloader : IUpdateDownloader
    {
        // An installer is about 60 MB; far more isn't one
        public const long MaxFileBytes = 300L * 1024 * 1024;

        private const long MaxTextBytes = 64 * 1024;

        private static readonly Lazy<HttpClient> SharedClient = new Lazy<HttpClient>(() => new HttpClient(new HttpClientHandler
        {
            DefaultProxyCredentials = CredentialCache.DefaultCredentials
        })
        {
            Timeout = TimeSpan.FromMinutes(15)
        });

        private readonly HttpClient client;

        /// <param name="handler">Tests pass a fake handler. Null uses one shared client with the system proxy.</param>
        public UpdateDownloader(HttpMessageHandler handler = null)
        {
            client = handler == null ? SharedClient.Value : new HttpClient(handler);
        }

        public async Task<string> GetTextAsync(string url, CancellationToken cancellationToken)
        {
            using var response = await SendAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > MaxTextBytes)
            {
                throw new InvalidDataException("The file is too big to be a checksum list.");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length > MaxTextBytes)
            {
                throw new InvalidDataException("The file is too big to be a checksum list.");
            }

            return System.Text.Encoding.UTF8.GetString(bytes);
        }

        public async Task DownloadAsync(string url, string file, CancellationToken cancellationToken)
        {
            using var response = await SendAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > MaxFileBytes)
            {
                throw new InvalidDataException("The file is too big to be an installer.");
            }

            var partial = file + ".partial";
            try
            {
                using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxFileBytes)
                        {
                            throw new InvalidDataException("The file is too big to be an installer.");
                        }

                        await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                }

                File.Move(partial, file, true);
            }
            finally
            {
                if (File.Exists(partial))
                {
                    File.Delete(partial);
                }
            }
        }

        private async Task<HttpResponseMessage> SendAsync(string url, CancellationToken cancellationToken)
        {
            // Only this repository's release files: the URL came from GitHub's answer, and the redirect it gives must stay on https
            if (!GitHubReleaseSource.IsReleasePage(url))
            {
                throw new InvalidDataException("Not a file of this repository's releases.");
            }

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue(Runner.AppName, UpdateChecker.Normalize(Version.Parse(Runner.Version)).ToString(3)));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            {
                response.Dispose();
                throw new HttpRequestException("The download left https.");
            }

            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                throw new HttpRequestException($"GitHub answered {(int)response.StatusCode}.", null, response.StatusCode);
            }

            return response;
        }
    }
}
