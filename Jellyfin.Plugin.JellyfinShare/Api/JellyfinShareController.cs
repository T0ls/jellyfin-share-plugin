using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Mime;
using System.Security.Claims;
using System.Text;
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
/// Item routes forward to the sidecar's plugin API with the authenticated user's ID; library routes are for
/// administrators and carry no user. Sidecar answers pass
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

    private const string LibrariesPath = "libraries";

    private const string LibrariesPreviewPath = "libraries/preview";

    private const string CatalogPath = "catalog";

    private const string MePath = "me";

    private const string MeLibrariesPath = "me/libraries";

    private const string MeLibrariesPreviewPath = "me/libraries/preview";

    private const string MePreferencesPath = "me/preferences";

    private const string SidecarTooOld = "The sidecar does not serve plugin API v2. Update jellyfin-share to 3.0.0 or later.";

    private const string PluginTooOld = "The sidecar no longer serves the plugin API this plugin uses. Update the Jellyfin Share plugin.";

    /// <summary>
    /// Limit for request bodies (library settings, preferences): far above any real number of libraries.
    /// </summary>
    private const int MaxBodyBytes = 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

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
                var code = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var c) ? c.GetString() : null;
                var message = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var m) ? m.GetString() : null;
                return response.StatusCode switch
                {
                    StatusCodes.Status404NotFound when code == "not_found" => new SidecarStatus(true, false, null, SidecarTooOld),
                    StatusCodes.Status410Gone => new SidecarStatus(true, false, null, PluginTooOld),
                    _ => new SidecarStatus(true, false, null, $"HTTP {response.StatusCode}: {message}"),
                };
            }

            var version = root.TryGetProperty("apiVersion", out var v) && v.TryGetInt32(out var n) ? n : (int?)null;
            if (version != SidecarClient.ApiVersion)
            {
                return new SidecarStatus(true, false, version, version > SidecarClient.ApiVersion ? PluginTooOld : SidecarTooOld);
            }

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
        => ForwardAsUser(HttpMethod.Get, ItemPath(itemId), SidecarClient.ReadTimeout, cancellationToken);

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
        => ForwardAsUser(HttpMethod.Put, SharePath(itemId, recipientId), SidecarClient.ChangeTimeout, cancellationToken);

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
        => ForwardAsUser(HttpMethod.Delete, SharePath(itemId, recipientId), SidecarClient.ChangeTimeout, cancellationToken);

    /// <summary>
    /// Lists the libraries the current user can borrow from.
    /// </summary>
    /// <remarks>
    /// Empty when nothing is lent to the user. A <c>404 not_found</c> means a sidecar that does not serve plugin
    /// API v2 (before 3.0.0), so the client hides borrowing.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The lending libraries from the sidecar, or an error.</returns>
    [HttpGet("Catalog")]
    [Authorize]
    public Task<IActionResult> GetCatalog(CancellationToken cancellationToken)
        => ForwardAsUser(HttpMethod.Get, CatalogPath, SidecarClient.ReadTimeout, cancellationToken);

    /// <summary>
    /// Gets one page of the movies or series of a library lent to the current user.
    /// </summary>
    /// <remarks>
    /// Only <c>search</c>, <c>startIndex</c> and <c>limit</c> are forwarded; the sidecar validates them and
    /// answers <c>400 invalid_request</c> for malformed values.
    /// </remarks>
    /// <param name="libraryId">The lending library's ID.</param>
    /// <param name="search">Text to search for, matched by Jellyfin.</param>
    /// <param name="startIndex">Index of the first item.</param>
    /// <param name="limit">Maximum number of items.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The page from the sidecar, or an error.</returns>
    [HttpGet("Catalog/{libraryId:guid}")]
    [Authorize]
    public Task<IActionResult> GetCatalogLibrary(
        [FromRoute] Guid libraryId,
        [FromQuery] string? search,
        [FromQuery] string? startIndex,
        [FromQuery] string? limit,
        CancellationToken cancellationToken)
    {
        var query = new StringBuilder();
        AddQuery(query, "search", search);
        AddQuery(query, "startIndex", startIndex);
        AddQuery(query, "limit", limit);
        var path = CatalogPath + "/" + FormatId(libraryId) + query;
        return ForwardAsUser(HttpMethod.Get, path, SidecarClient.ReadTimeout, cancellationToken);
    }

    /// <summary>
    /// Tells whether the current user can borrow an item reached by a direct link, and its borrow state.
    /// </summary>
    /// <param name="itemId">The item in the lending library. Episodes and seasons resolve to their series.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The borrow state with the item's name and year, or an error.</returns>
    [HttpGet("Borrows/{itemId:guid}")]
    [Authorize]
    public Task<IActionResult> GetBorrow([FromRoute] Guid itemId, CancellationToken cancellationToken)
        => ForwardAsUser(HttpMethod.Get, BorrowPath(itemId), SidecarClient.ReadTimeout, cancellationToken);

    /// <summary>
    /// Borrows an item from a library lent to the current user.
    /// </summary>
    /// <param name="itemId">The item in the lending library. Episodes and seasons resolve to their series.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The borrow state after the change, or an error.</returns>
    [HttpPut("Borrows/{itemId:guid}")]
    [Authorize]
    public Task<IActionResult> Borrow([FromRoute] Guid itemId, CancellationToken cancellationToken)
        => ForwardAsUser(HttpMethod.Put, BorrowPath(itemId), SidecarClient.ChangeTimeout, cancellationToken);

    /// <summary>
    /// Keeps a borrowed item: the sidecar copies its files into the user's library, borrowing it first if needed.
    /// </summary>
    /// <param name="itemId">The item in the lending library.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The borrow state with the copy started, or an error such as <c>507 insufficient_space</c>.</returns>
    [HttpPut("Borrows/{itemId:guid}/Keep")]
    [Authorize]
    public Task<IActionResult> Keep([FromRoute] Guid itemId, CancellationToken cancellationToken)
        => ForwardAsUser(HttpMethod.Put, BorrowPath(itemId) + "/keep", SidecarClient.ChangeTimeout, cancellationToken);

    /// <summary>
    /// Returns a borrowed or received item, identified by the item in the lending library.
    /// </summary>
    /// <param name="itemId">The item in the lending library.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The borrow state after the change, or an error.</returns>
    [HttpDelete("Borrows/{itemId:guid}")]
    [Authorize]
    public Task<IActionResult> ReturnBorrow([FromRoute] Guid itemId, CancellationToken cancellationToken)
        => ForwardAsUser(HttpMethod.Delete, BorrowPath(itemId), SidecarClient.ChangeTimeout, cancellationToken);

    /// <summary>
    /// Tells whether an item in the current user's libraries is a borrow or a share they received.
    /// </summary>
    /// <param name="itemId">The item as the user sees it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The received state, <c>404 not_received</c>, or another error.</returns>
    [HttpGet("Received/{itemId:guid}")]
    [Authorize]
    public Task<IActionResult> GetReceived([FromRoute] Guid itemId, CancellationToken cancellationToken)
        => ForwardAsUser(HttpMethod.Get, ReceivedPath(itemId), SidecarClient.ReadTimeout, cancellationToken);

    /// <summary>
    /// Returns a borrowed or received item, identified by the user's copy.
    /// </summary>
    /// <param name="itemId">The item as the user sees it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The received state after the change, or an error.</returns>
    [HttpDelete("Received/{itemId:guid}")]
    [Authorize]
    public Task<IActionResult> ReturnReceived([FromRoute] Guid itemId, CancellationToken cancellationToken)
        => ForwardAsUser(HttpMethod.Delete, ReceivedPath(itemId), SidecarClient.ChangeTimeout, cancellationToken);

    /// <summary>
    /// Gets the movie and series libraries with their ownership settings, owners, receivers and problems.
    /// </summary>
    /// <remarks>
    /// The sidecar stores the settings; the plugin keeps no copy. A <c>404 not_found</c> means a sidecar before
    /// 3.0.0, which does not serve plugin API v2.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The libraries from the sidecar, or an error.</returns>
    [HttpGet("Libraries")]
    [Authorize(Policy = "RequiresElevation")]
    public Task<IActionResult> GetLibraries(CancellationToken cancellationToken)
        => Forward(HttpMethod.Get, LibrariesPath, null, null, SidecarClient.ReadTimeout, cancellationToken);

    /// <summary>
    /// Replaces the library ownership settings.
    /// </summary>
    /// <remarks>
    /// The JSON body, <c>{"revision": n, "libraries": {"id": {"owners": [...], "receive": ..., "lend": ...}}}</c>,
    /// is forwarded unchanged; the sidecar validates it. A stale revision answers <c>409 conflict</c>.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The libraries after the change, as for <see cref="GetLibraries"/>, or an error.</returns>
    [HttpPut("Libraries")]
    [Authorize(Policy = "RequiresElevation")]
    [Consumes(MediaTypeNames.Application.Json)]
    public Task<IActionResult> PutLibraries(CancellationToken cancellationToken)
        => ForwardBody(HttpMethod.Put, LibrariesPath, null, SidecarClient.ChangeTimeout, cancellationToken);

    /// <summary>
    /// Computes the libraries as the given settings would leave them, without saving anything.
    /// </summary>
    /// <remarks>
    /// Takes the same body as <see cref="PutLibraries"/>, forwarded unchanged; the revision is not checked. A
    /// <c>404 not_found</c> means a sidecar before 3.0.0.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The previewed libraries, as for <see cref="GetLibraries"/>, or an error.</returns>
    [HttpPost("Libraries/Preview")]
    [Authorize(Policy = "RequiresElevation")]
    [Consumes(MediaTypeNames.Application.Json)]
    public Task<IActionResult> PreviewLibraries(CancellationToken cancellationToken)
        => ForwardBody(HttpMethod.Post, LibrariesPreviewPath, null, SidecarClient.ReadTimeout, cancellationToken);

    /// <summary>
    /// Gets the current user's Jellyfin Share settings: their preferences and the libraries they own.
    /// </summary>
    /// <remarks>
    /// For the settings page in the user's own preferences. A <c>404 not_found</c> means a sidecar before 3.1.0.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The settings from the sidecar, or an error.</returns>
    [HttpGet("Me")]
    [Authorize]
    public Task<IActionResult> GetMe(CancellationToken cancellationToken)
        => ForwardAsUser(HttpMethod.Get, MePath, SidecarClient.ReadTimeout, cancellationToken);

    /// <summary>
    /// Changes receiving and lending of libraries the current user owns.
    /// </summary>
    /// <remarks>
    /// The JSON body, <c>{"revision": n, "libraries": {"id": {"receive": ..., "lend": ...}}}</c>, is forwarded
    /// unchanged; the sidecar validates it and answers <c>403 owner_editing_disabled</c> when the administrator turned
    /// owner editing off.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The settings after the change, as for <see cref="GetMe"/>, or an error.</returns>
    [HttpPut("Me/Libraries")]
    [Authorize]
    [Consumes(MediaTypeNames.Application.Json)]
    public Task<IActionResult> PutMyLibraries(CancellationToken cancellationToken)
        => ForwardBodyAsUser(HttpMethod.Put, MeLibrariesPath, SidecarClient.ChangeTimeout, cancellationToken);

    /// <summary>
    /// Computes the current user's settings as <see cref="PutMyLibraries"/> would leave them, without saving.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The previewed settings, as for <see cref="GetMe"/>, or an error.</returns>
    [HttpPost("Me/Libraries/Preview")]
    [Authorize]
    [Consumes(MediaTypeNames.Application.Json)]
    public Task<IActionResult> PreviewMyLibraries(CancellationToken cancellationToken)
        => ForwardBodyAsUser(HttpMethod.Post, MeLibrariesPreviewPath, SidecarClient.ReadTimeout, cancellationToken);

    /// <summary>
    /// Gets the current user's preferences, such as whether the Web client shows its buttons.
    /// </summary>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The preferences from the sidecar, or an error.</returns>
    [HttpGet("Me/Preferences")]
    [Authorize]
    public Task<IActionResult> GetMyPreferences(CancellationToken cancellationToken)
        => ForwardAsUser(HttpMethod.Get, MePreferencesPath, SidecarClient.ReadTimeout, cancellationToken);

    /// <summary>
    /// Changes the current user's preferences.
    /// </summary>
    /// <remarks>
    /// The JSON body, for example <c>{"showControls": false}</c>, is forwarded unchanged; the sidecar validates it.
    /// </remarks>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The stored preferences, or an error.</returns>
    [HttpPut("Me/Preferences")]
    [Authorize]
    [Consumes(MediaTypeNames.Application.Json)]
    public Task<IActionResult> PutMyPreferences(CancellationToken cancellationToken)
        => ForwardBodyAsUser(HttpMethod.Put, MePreferencesPath, SidecarClient.ReadTimeout, cancellationToken);

    private static string FormatId(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    private static string ItemPath(Guid itemId) => "items/" + FormatId(itemId);

    private static string SharePath(Guid itemId, Guid recipientId) => ItemPath(itemId) + "/shares/" + FormatId(recipientId);

    private static string BorrowPath(Guid itemId) => "borrows/" + FormatId(itemId);

    private static string ReceivedPath(Guid itemId) => "received/" + FormatId(itemId);

    /// <summary>
    /// Appends a query parameter, percent-encoded, unless the client left it out.
    /// </summary>
    private static void AddQuery(StringBuilder query, string name, string? value)
    {
        if (value is null)
        {
            return;
        }

        query.Append(query.Length == 0 ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
    }

    private static Guid? GetUserId(ClaimsPrincipal user)
        => Guid.TryParse(user.FindFirst(UserIdClaim)?.Value, out var id) && id != Guid.Empty ? id : null;

    /// <summary>
    /// Forwards a JSON body as the signed-in user, as <see cref="ForwardBody"/> does.
    /// </summary>
    private Task<IActionResult> ForwardBodyAsUser(HttpMethod method, string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var userId = GetUserId(User);
        return userId is null
            ? Task.FromResult<IActionResult>(UserRequired())
            : ForwardBody(method, path, userId, timeout, cancellationToken);
    }

    /// <summary>
    /// Forwards a JSON body unchanged. The sidecar validates it; the plugin only bounds its size and requires UTF-8.
    /// </summary>
    private async Task<IActionResult> ForwardBody(
        HttpMethod method,
        string path,
        Guid? userId,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (Request.ContentLength > MaxBodyBytes)
        {
            return TooLarge();
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return TooLarge();
            }

            buffer.Write(chunk, 0, read);
        }

        string body;
        try
        {
            body = StrictUtf8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (DecoderFallbackException)
        {
            return Error(StatusCodes.Status400BadRequest, ErrorCodes.InvalidRequest, "The request body is not valid UTF-8.");
        }

        return await Forward(method, path, userId, body, timeout, cancellationToken).ConfigureAwait(false);

        ObjectResult TooLarge() => Error(
            StatusCodes.Status413PayloadTooLarge,
            ErrorCodes.InvalidRequest,
            "The request body is too large.");
    }

    private Task<IActionResult> ForwardAsUser(HttpMethod method, string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var userId = GetUserId(User);
        return userId is null
            ? Task.FromResult<IActionResult>(UserRequired())
            : Forward(method, path, userId, null, timeout, cancellationToken);
    }

    /// <summary>
    /// API keys authenticate without a user; sharing, borrowing and personal settings always act as a user.
    /// </summary>
    private ObjectResult UserRequired()
    {
        Response.Headers.CacheControl = "no-store";
        return Error(StatusCodes.Status403Forbidden, ErrorCodes.UserRequired, "Sharing and borrowing require signing in as a Jellyfin user.");
    }

    private async Task<IActionResult> Forward(
        HttpMethod method,
        string path,
        Guid? userId,
        string? jsonBody,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";

        SidecarResponse response;
        try
        {
            response = await _sidecar.SendAsync(method, path, userId, jsonBody, timeout, cancellationToken).ConfigureAwait(false);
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

    /// <summary>The request body could not be forwarded (too large, or not UTF-8). Same code as the sidecar's.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>A Jellyfin request would delete files of an item shared through a symlink, that is, the owner's files.</summary>
    public const string SharedItemProtected = "shared_item_protected";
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
