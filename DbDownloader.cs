using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.ModelDerivative;
using Autodesk.ModelDerivative.Model;
using Autodesk.SDKManager;

namespace SVF.PropDbReader
{
    /// <summary>
    /// Handles downloading and caching of the Autodesk property database derivative.
    /// </summary>
    public class DbDownloader : IDisposable
    {
        // Cookies are forwarded by hand per request. A shared cookie container would replay
        // one caller's signed cookies on another caller's requests.
        private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
        {
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        private readonly string _accessToken;
        private readonly string _region;
        private readonly string _cacheDir;
        private readonly ModelDerivativeClient _modelDerivativeClient;
        private readonly SDKManager? _sdkManager;
        private bool _disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="DbDownloader"/> class.
        /// </summary>
        /// <param name="accessToken">Autodesk access token.</param>
        /// <param name="region">APS region (e.g., "US").</param>
        public DbDownloader(string accessToken, string region = "US")
        {
            ArgumentNullException.ThrowIfNull(accessToken);

            _accessToken = accessToken;
            _region = region;
            _cacheDir = Path.Combine(Path.GetTempPath(), "dbcache");
            Directory.CreateDirectory(_cacheDir);
            _sdkManager = SdkManagerBuilder
                                  .Create()
                                  .Add(new ApsConfiguration())
                                  .Add(ResiliencyConfiguration.CreateDefault())
                                  .Build();
            _modelDerivativeClient = new ModelDerivativeClient(_sdkManager);
        }

        /// <summary>
        /// Downloads (or retrieves from cache) the property database for the given URN.
        /// Returns a path to the cached file.
        /// </summary>
        /// <param name="urn">The model URN.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The local path to the property database, or null if the derivative could not be found.</returns>
        public async Task<string?> DownloadPropertiesDatabaseAsync(string urn, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(urn);

            // The manifest request runs on every call, including cache hits, so a token that
            // has no access to the model cannot read a copy cached by another caller.
            var derivativeUrn = await FindPropertyDatabaseDerivativeUrnAsync(urn, _accessToken).ConfigureAwait(false);

            if (derivativeUrn == null)
                return null;

            string cacheName = GetCacheFileName(urn);
            string cacheFile = Path.Combine(_cacheDir, cacheName);

            if (!IsFileValid(cacheFile))
            {
                // Unique per download so concurrent requests for one model do not collide.
                string tempDownloadPath = Path.Combine(_cacheDir, $"{Guid.NewGuid():N}.tmp");
                try
                {
                    await DownloadDerivativeWithCookiesAsync(urn, derivativeUrn, _accessToken, tempDownloadPath, cancellationToken).ConfigureAwait(false);

                    if (!IsFileValid(tempDownloadPath))
                        return null;

                    File.Move(tempDownloadPath, cacheFile, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tempDownloadPath))
                        File.Delete(tempDownloadPath);
                }
            }
            return cacheFile;
        }

        /// <summary>
        /// Builds the cache file name. URNs are case-sensitive Base64, so the name is keyed on a hash
        /// of the exact URN: the sanitized form alone maps different models to the same file.
        /// </summary>
        internal static string GetCacheFileName(string urn)
        {
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(urn)));
            return $"{hash}_properties.sdb";
        }

        /// <summary>
        /// Sanitizes a URN string into a safe filename by replacing non-alphanumeric characters with underscores.
        /// </summary>
        public static string SanitizeFilename(string urn)
        {
            return string.Create(urn.Length, urn, static (span, s) =>
            {
                for (int i = 0; i < s.Length; i++)
                    span[i] = char.IsLetterOrDigit(s[i]) ? char.ToLowerInvariant(s[i]) : '_';
            });
        }

        private static bool IsFileValid(string filePath)
        {
            try
            {
                var info = new FileInfo(filePath);
                return info.Exists && info.Length > 100;
            }
            catch
            {
                return false;
            }
        }

        private async Task<string?> FindPropertyDatabaseDerivativeUrnAsync(string urn, string accessToken)
        {
            var manifest = await _modelDerivativeClient.GetManifestAsync(urn: urn, accessToken: accessToken).ConfigureAwait(false);
            var manifestHelper = new ManifestHelper(manifest);
            var pdb = manifestHelper.Search(
                type: "resource",
                role: "Autodesk.CloudPlatform.PropertyDatabase"
                ).FirstOrDefault();

            return pdb?.Urn;
        }

        /// <summary>
        /// Downloads the derivative using signed cookies.
        /// </summary>
        private static async Task DownloadDerivativeWithCookiesAsync(string urn, string derivativeUrn, string accessToken, string outputPath, CancellationToken cancellationToken)
        {
            string cookiesUrl = $"https://developer.api.autodesk.com/modelderivative/v2/designdata/{Uri.EscapeDataString(urn)}/manifest/{Uri.EscapeDataString(derivativeUrn)}/signedcookies";

            var req = new HttpRequestMessage(HttpMethod.Get, cookiesUrl);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            using var resp = await SharedHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            // Read only the JSON metadata as a string (small)
            using var jsonStream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(jsonStream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var fileUrl = doc.RootElement.GetProperty("url").GetString();
            if (!Uri.TryCreate(fileUrl, UriKind.Absolute, out var fileUri) || fileUri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("The derivative download URL is not an HTTPS URL.");

            var cookies = string.Join("; ",
                resp.Headers.TryGetValues("Set-Cookie", out var setCookies)
                    ? setCookies.Select(c => c.Split(';')[0])
                    : Array.Empty<string>());

            var fileReq = new HttpRequestMessage(HttpMethod.Get, fileUri);
            if (!string.IsNullOrEmpty(cookies))
                fileReq.Headers.Add("Cookie", cookies);

            using var fileResp = await SharedHttpClient.SendAsync(fileReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            fileResp.EnsureSuccessStatusCode();

            // Stream the file directly to disk, no RAM buffering
            using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
            using var stream = await fileResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await stream.CopyToAsync(fs, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Disposes managed resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases managed and/or unmanaged resources.
        /// </summary>
        /// <param name="disposing">True if called from <see cref="Dispose()"/>; false if called from the finalizer.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            if (disposing)
            {
                if (_modelDerivativeClient is IDisposable disposableClient)
                    disposableClient.Dispose();
                if (_sdkManager is IDisposable disposableSdk)
                    disposableSdk.Dispose();
            }

            _disposed = true;
        }

        /// <summary>
        /// Destructor.
        /// </summary>
        ~DbDownloader()
        {
            Dispose(disposing: false);
        }
    }
}
