using System;
using System.Net.Http;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.JellyfinShare.Api;

/// <summary>
/// Endpoints served by Jellyfin under /JellyfinShare.
/// </summary>
[ApiController]
[Route("JellyfinShare")]
[Produces(MediaTypeNames.Application.Json)]
public class JellyfinShareController : ControllerBase
{
    private static readonly TimeSpan _statusTimeout = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="JellyfinShareController"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    public JellyfinShareController(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// Checks whether the configured sidecar answers its health check.
    /// </summary>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Whether the sidecar is reachable, and the error otherwise.</returns>
    [HttpGet("Status")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<SidecarStatus>> GetStatus(CancellationToken cancellationToken)
    {
        var configured = Plugin.Instance?.Configuration.SidecarUrl;
        if (!Uri.TryCreate(configured, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            return new SidecarStatus(false, "The sidecar URL is not a valid HTTP(S) address.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_statusTimeout);
        try
        {
            var client = _httpClientFactory.CreateClient();
            using var response = await client
                .GetAsync(new Uri(baseUri, "health"), timeout.Token)
                .ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? new SidecarStatus(true, null)
                : new SidecarStatus(false, $"HTTP {(int)response.StatusCode}");
        }
        catch (HttpRequestException ex)
        {
            return new SidecarStatus(false, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SidecarStatus(false, "Timed out.");
        }
    }
}

/// <summary>
/// Result of a sidecar connection check.
/// </summary>
/// <param name="Reachable">Whether the sidecar answered its health check.</param>
/// <param name="Error">Why the check failed, if it did.</param>
public record SidecarStatus(bool Reachable, string? Error);
