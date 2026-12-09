using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinShare.Configuration;

namespace Jellyfin.Plugin.JellyfinShare.Sidecar;

/// <summary>
/// Sends requests to the sidecar's plugin API (v2, sidecar 3.0.0 and later), defined in the sidecar repo's docs/plugin-api.md.
/// </summary>
public class SidecarClient
{
    /// <summary>
    /// Timeout for reads. Share changes use <see cref="ChangeTimeout"/>.
    /// </summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Timeout for share and unshare. The API asks for at least 60 seconds, since operations are serialized
    /// and large folders take one hardlink per file.
    /// </summary>
    public static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// The plugin API version this plugin speaks. Sidecars before 3.0.0 answer its routes with 404, and sidecars
    /// that dropped it answer 410 <c>api_version_unsupported</c>.
    /// </summary>
    public const int ApiVersion = 2;

    private const string ApiPrefix = "plugin/v2/";

    private const string ClientScriptPath = "jellyfin-share/client.js";

    private const int MaxClientScriptBytes = 1024 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="SidecarClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    public SidecarClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// Sends a request without a body to the plugin API and reads the whole response.
    /// </summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="relativePath">Path below /plugin/v2/, built only from fixed segments and formatted GUIDs.</param>
    /// <param name="userId">The authenticated Jellyfin user, for item routes.</param>
    /// <param name="timeout">How long to wait for the sidecar.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The sidecar's answer.</returns>
    /// <exception cref="SidecarException">The plugin is not configured, or the sidecar cannot be reached in time.</exception>
    public Task<SidecarResponse> SendAsync(
        HttpMethod method,
        string relativePath,
        Guid? userId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
        => SendAsync(method, relativePath, userId, null, timeout, cancellationToken);

    /// <summary>
    /// Sends a request to the plugin API and reads the whole response.
    /// </summary>
    /// <param name="method">HTTP method.</param>
    /// <param name="relativePath">Path below /plugin/v2/, built only from fixed segments and formatted GUIDs.</param>
    /// <param name="userId">The authenticated Jellyfin user, for item routes.</param>
    /// <param name="jsonBody">A JSON body, sent as is, or null for none.</param>
    /// <param name="timeout">How long to wait for the sidecar.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The sidecar's answer.</returns>
    /// <exception cref="SidecarException">The plugin is not configured, or the sidecar cannot be reached in time.</exception>
    public async Task<SidecarResponse> SendAsync(
        HttpMethod method,
        string relativePath,
        Guid? userId,
        string? jsonBody,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration
            ?? throw new SidecarException(SidecarFailure.NotConfigured, "The plugin is not loaded.");
        var baseUri = GetBaseUri(config);
        if (!IsValidToken(config.PluginToken))
        {
            throw new SidecarException(
                SidecarFailure.NotConfigured,
                "The plugin token is missing or invalid. Set it to the sidecar's PLUGIN_TOKEN.");
        }

        using var request = new HttpRequestMessage(method, new Uri(baseUri, ApiPrefix + relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.PluginToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (userId is Guid id)
        {
            request.Headers.Add("X-Jellyfin-User-Id", id.ToString("N", CultureInfo.InvariantCulture));
        }

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            using var response = await client.SendAsync(request, timeoutSource.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeoutSource.Token).ConfigureAwait(false);
            var isJson = string.Equals(
                response.Content.Headers.ContentType?.MediaType,
                "application/json",
                StringComparison.OrdinalIgnoreCase);
            return new SidecarResponse((int)response.StatusCode, isJson ? body : null);
        }
        catch (HttpRequestException ex)
        {
            throw new SidecarException(SidecarFailure.Unreachable, ex.Message, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SidecarException(SidecarFailure.Timeout, "The sidecar did not answer in time.", ex);
        }
    }

    /// <summary>
    /// Downloads the Web client, which the sidecar serves publicly at /jellyfin-share/client.js.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The script.</returns>
    /// <exception cref="SidecarException">The URL is invalid, or the sidecar does not serve the script in time.</exception>
    public async Task<byte[]> GetClientScriptAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration
            ?? throw new SidecarException(SidecarFailure.NotConfigured, "The plugin is not loaded.");
        var uri = new Uri(GetBaseUri(config), ClientScriptPath);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(ReadTimeout);
        try
        {
            var client = _httpClientFactory.CreateClient();
            client.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            client.MaxResponseContentBufferSize = MaxClientScriptBytes;
            using var response = await client.GetAsync(uri, timeoutSource.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new SidecarException(
                    SidecarFailure.Unreachable,
                    $"GET {ClientScriptPath} returned HTTP {(int)response.StatusCode}.");
            }

            return await response.Content.ReadAsByteArrayAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new SidecarException(SidecarFailure.Unreachable, ex.Message, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SidecarException(SidecarFailure.Timeout, "The sidecar did not answer in time.", ex);
        }
    }

    private static Uri GetBaseUri(PluginConfiguration config)
    {
        if (!Uri.TryCreate(config.SidecarUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new SidecarException(SidecarFailure.NotConfigured, "The sidecar URL is not a valid HTTP(S) address.");
        }

        // Keep a path prefix such as http://host/share when resolving relative paths.
        return uri.AbsolutePath.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
    }

    /// <summary>
    /// Applies the sidecar's own rule for PLUGIN_TOKEN: 32 to 512 characters from A-Z a-z 0-9 . _ ~ + / = -.
    /// </summary>
    private static bool IsValidToken(string? token)
    {
        if (token is null || token.Length < 32 || token.Length > 512)
        {
            return false;
        }

        foreach (var c in token)
        {
            if (!char.IsAsciiLetterOrDigit(c) && !"._~+/=-".Contains(c, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// A response from the sidecar.
/// </summary>
/// <param name="StatusCode">HTTP status code.</param>
/// <param name="JsonBody">The body, or null when the sidecar did not answer with JSON.</param>
public record SidecarResponse(int StatusCode, string? JsonBody);

/// <summary>
/// Why a request could not get an answer from the sidecar.
/// </summary>
public enum SidecarFailure
{
    /// <summary>The sidecar URL or token is missing or invalid.</summary>
    NotConfigured,

    /// <summary>The connection failed.</summary>
    Unreachable,

    /// <summary>The sidecar did not answer in time.</summary>
    Timeout
}

/// <summary>
/// A request to the sidecar that got no answer.
/// </summary>
public class SidecarException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SidecarException"/> class.
    /// </summary>
    /// <param name="failure">Why the request failed.</param>
    /// <param name="message">Description for administrators.</param>
    /// <param name="innerException">The underlying error.</param>
    public SidecarException(SidecarFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    /// <summary>
    /// Gets why the request failed.
    /// </summary>
    public SidecarFailure Failure { get; }
}
