using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Mime;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinShare.Sidecar;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinShare.Api;

/// <summary>
/// Endpoints served by Jellyfin under /JellyfinShare.
/// </summary>
/// <remarks>
/// Item routes forward to the sidecar's plugin API with the authenticated user's ID. Sidecar answers pass
/// through unchanged, including errors in the form <c>{"code": "...", "message": "..."}</c>. Failures on the
/// plugin side use the same form, with the codes in <see cref="ErrorCodes"/>.
/// </remarks>
[ApiController]
[Route("JellyfinShare")]
[Produces(MediaTypeNames.Application.Json)]
public class JellyfinShareController : ControllerBase
{
    /// <summary>
    /// Claim that holds the Jellyfin user ID (Jellyfin.Api.Constants.InternalClaimTypes.UserId).
    /// </summary>
    private const string UserIdClaim = "Jellyfin-UserId";

    private readonly SidecarClient _sidecar;
    private readonly ILogger<JellyfinShareController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="JellyfinShareController"/> class.
    /// </summary>
    /// <param name="sidecar">Client for the sidecar's plugin API.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{T}"/> interface.</param>
    public JellyfinShareController(SidecarClient sidecar, ILogger<JellyfinShareController> logger)
    {
        _sidecar = sidecar;
        _logger = logger;
    }

    /// <summary>
    /// Checks the connection to the sidecar's plugin API, including the shared token.
    /// </summary>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Whether the sidecar is reachable and ready, and the error otherwise.</returns>
    [HttpGet("Status")]
    [Authorize(Policy = "RequiresElevation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<SidecarStatus>> GetStatus(CancellationToken cancellationToken)
    {
        SidecarResponse response;
        try
        {
            response = await _sidecar
                .SendAsync(HttpMethod.Get, "status", null, SidecarClient.ReadTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SidecarException ex)
        {
            return new SidecarStatus(false, false, null, ex.Message);
        }

        if (response.JsonBody is null)
        {
            return new SidecarStatus(false, false, null, $"HTTP {response.StatusCode} without a JSON body. Is this the sidecar's address?");
        }

        try
        {
            using var json = JsonDocument.Parse(response.JsonBody);
            var root = json.RootElement;
            if (response.StatusCode != StatusCodes.Status200OK)
            {
                var message = root.TryGetProperty("message", out var m) ? m.GetString() : null;
                return new SidecarStatus(true, false, null, $"HTTP {response.StatusCode}: {message}");
            }

            var version = root.TryGetProperty("apiVersion", out var v) && v.TryGetInt32(out var n) ? n : (int?)null;
            var ready = root.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True;
            return new SidecarStatus(
                true,
                ready,
                version,
                ready ? null : "The sidecar has not read users and libraries from Jellyfin yet.");
        }
        catch (JsonException)
        {
            return new SidecarStatus(false, false, null, "The sidecar answered with invalid JSON.");
        }
    }

    /// <summary>
    /// Serves the Web client, forwarded from the sidecar, which keeps the only copy.
    /// </summary>
    /// <remarks>
    /// Public, like the rest of Jellyfin Web: index.html loads it before the user signs in.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The script, or 502 when the sidecar does not serve it.</returns>
    [HttpGet("client.js")]
    [AllowAnonymous]
    [Produces("text/javascript")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> GetClientScript(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-cache";
        try
        {
            var script = await _sidecar.GetClientScriptAsync(cancellationToken).ConfigureAwait(false);
            return File(script, "text/javascript; charset=utf-8");
        }
        catch (SidecarException ex)
        {
            _logger.LogWarning("Jellyfin Share: cannot load client.js from the sidecar: {Reason}", ex.Message);
            return new ContentResult
            {
                StatusCode = StatusCodes.Status502BadGateway,
                Content = "/* The sharing client is unavailable. See the Jellyfin log. */",
                ContentType = "text/javascript; charset=utf-8",
            };
        }
    }

    /// <summary>
    /// Gets the share state of an item owned by the current user.
    /// </summary>
    /// <param name="itemId">The item ID. Episodes and seasons resolve to their series.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The item state from the sidecar, or an error.</returns>
    [HttpGet("Items/{itemId:guid}")]
    [Authorize]
    public Task<IActionResult> GetItem([FromRoute] Guid itemId, CancellationToken cancellationToken)
        => Forward(HttpMethod.Get, ItemPath(itemId), SidecarClient.ReadTimeout, cancellationToken);

    /// <summary>
    /// Shares an item owned by the current user with another user.
    /// </summary>
    /// <param name="itemId">The item ID.</param>
    /// <param name="recipientId">The recipient's user ID.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The item state after the change, or an error.</returns>
    [HttpPut("Items/{itemId:guid}/Shares/{recipientId:guid}")]
    [Authorize]
    public Task<IActionResult> Share([FromRoute] Guid itemId, [FromRoute] Guid recipientId, CancellationToken cancellationToken)
        => Forward(HttpMethod.Put, SharePath(itemId, recipientId), SidecarClient.ChangeTimeout, cancellationToken);

    /// <summary>
    /// Removes a share of an item owned by the current user.
    /// </summary>
    /// <param name="itemId">The item ID.</param>
    /// <param name="recipientId">The recipient's user ID.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The item state after the change, or an error.</returns>
    [HttpDelete("Items/{itemId:guid}/Shares/{recipientId:guid}")]
    [Authorize]
    public Task<IActionResult> Unshare([FromRoute] Guid itemId, [FromRoute] Guid recipientId, CancellationToken cancellationToken)
        => Forward(HttpMethod.Delete, SharePath(itemId, recipientId), SidecarClient.ChangeTimeout, cancellationToken);

    private static string ItemPath(Guid itemId)
        => "items/" + itemId.ToString("N", CultureInfo.InvariantCulture);

    private static string SharePath(Guid itemId, Guid recipientId)
        => ItemPath(itemId) + "/shares/" + recipientId.ToString("N", CultureInfo.InvariantCulture);

    private static Guid? GetUserId(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirst(UserIdClaim)?.Value, out var id) && id != Guid.Empty ? id : null;

    private async Task<IActionResult> Forward(HttpMethod method, string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";

        // API keys authenticate without a user; sharing always acts as a user.
        var userId = GetUserId(User);
        if (userId is null)
        {
            return Error(StatusCodes.Status403Forbidden, ErrorCodes.UserRequired, "Sharing requires signing in as a Jellyfin user.");
        }

        SidecarResponse response;
        try
        {
            response = await _sidecar.SendAsync(method, path, userId, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (SidecarException ex)
        {
            _logger.LogWarning("Jellyfin Share: {Method} {Path} failed: {Reason}", method, path, ex.Message);
            return ex.Failure switch
            {
                SidecarFailure.NotConfigured => Error(
                    StatusCodes.Status503ServiceUnavailable,
                    ErrorCodes.NotConfigured,
                    "Sharing is not configured. Ask an administrator to check the Jellyfin Share plugin settings."),
                SidecarFailure.Timeout => Error(
                    StatusCodes.Status504GatewayTimeout,
                    ErrorCodes.SidecarTimeout,
                    "The sharing service did not answer in time. The change may still complete; reload to check."),
                _ => Error(
                    StatusCodes.Status502BadGateway,
                    ErrorCodes.SidecarUnavailable,
                    "The sharing service cannot be reached. Ask an administrator to check it."),
            };
        }

        if (response.JsonBody is null)
        {
            _logger.LogWarning("Jellyfin Share: {Method} {Path} returned HTTP {Status} without JSON", method, path, response.StatusCode);
            return Error(
                StatusCodes.Status502BadGateway,
                ErrorCodes.SidecarUnavailable,
                "The sharing service answered unexpectedly. Ask an administrator to check it.");
        }

        // A 401 would make Jellyfin Web treat the user's own session as expired, and it only means
        // that the plugin and sidecar tokens differ.
        if (response.StatusCode == StatusCodes.Status401Unauthorized)
        {
            _logger.LogError("Jellyfin Share: the sidecar rejected the plugin token. Set the same value as its PLUGIN_TOKEN");
            return Error(
                StatusCodes.Status503ServiceUnavailable,
                ErrorCodes.NotConfigured,
                "Sharing is not configured. Ask an administrator to check the Jellyfin Share plugin settings.");
        }

        if (response.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            _logger.LogWarning("Jellyfin Share: {Method} {Path} returned HTTP {Status}: {Body}", method, path, response.StatusCode, response.JsonBody);
        }

        return new ContentResult
        {
            StatusCode = response.StatusCode,
            Content = response.JsonBody,
            ContentType = MediaTypeNames.Application.Json,
        };
    }

    private ObjectResult Error(int statusCode, string code, string message)
        => new(new ShareError(code, message)) { StatusCode = statusCode };
}

/// <summary>
/// Error codes produced by the plugin itself. All others come from the sidecar's plugin API.
/// </summary>
public static class ErrorCodes
{
    /// <summary>The request was not made as a Jellyfin user (for example, with an API key).</summary>
    public const string UserRequired = "user_required";

    /// <summary>The sidecar URL or token is missing, invalid, or rejected by the sidecar.</summary>
    public const string NotConfigured = "plugin_not_configured";

    /// <summary>The sidecar could not be reached or answered without JSON.</summary>
    public const string SidecarUnavailable = "sidecar_unavailable";

    /// <summary>The sidecar did not answer in time.</summary>
    public const string SidecarTimeout = "sidecar_timeout";
}

/// <summary>
/// Error body, in the same form as the sidecar's.
/// </summary>
/// <param name="Code">Stable code for programs.</param>
/// <param name="Message">English text that can be shown to the user.</param>
public record ShareError(
    [property: System.Text.Json.Serialization.JsonPropertyName("code")] string Code,
    [property: System.Text.Json.Serialization.JsonPropertyName("message")] string Message);

/// <summary>
/// Result of a sidecar connection check.
/// </summary>
/// <param name="Reachable">Whether the sidecar answered with JSON.</param>
/// <param name="Ready">Whether the token was accepted and the sidecar has read users and libraries.</param>
/// <param name="ApiVersion">The plugin API version reported by the sidecar.</param>
/// <param name="Error">Why the check failed, if it did.</param>
public record SidecarStatus(bool Reachable, bool Ready, int? ApiVersion, string? Error);
