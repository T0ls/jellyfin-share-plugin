using System.Net;
using System.Security.Claims;
using System.Text;
using Jellyfin.Plugin.JellyfinShare.Api;
using Jellyfin.Plugin.JellyfinShare.Sidecar;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.JellyfinShare.Tests;

public class ControllerTests
{
    private static readonly Guid User = Guid.Parse("b96b1497-93e4-425e-8027-8cf422dc3e26");
    private static readonly Guid Item = Guid.Parse("d263f472-7893-34cd-98fa-252dd51d6bd8");
    private static readonly Guid Recipient = Guid.Parse("34892d74-de01-4b11-a7b6-0dd99f852b54");

    private readonly FakeSidecar _sidecar = new();

    public ControllerTests()
    {
        TestPlugin.Configure();
    }

    [Fact]
    public async Task ForwardsReadAsTheSignedInUser()
    {
        var controller = Controller();
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.OK, "{\"itemId\":\"x\"}"));

        var result = Assert.IsType<ContentResult>(await controller.GetItem(Item, CancellationToken.None));

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("{\"itemId\":\"x\"}", result.Content);
        Assert.Equal("application/json", result.ContentType);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        var request = _sidecar.Requests.Single();
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("http://sidecar:8000/plugin/v2/items/d263f472789334cd98fa252dd51d6bd8", request.Uri.ToString());
        Assert.Equal("b96b149793e4425e80278cf422dc3e26", request.UserId);
    }

    [Fact]
    public async Task ForwardsShareAndUnshare()
    {
        await Controller().Share(Item, Recipient, CancellationToken.None);
        await Controller().Unshare(Item, Recipient, CancellationToken.None);

        var expected = "http://sidecar:8000/plugin/v2/items/d263f472789334cd98fa252dd51d6bd8/shares/34892d74de014b11a7b60dd99f852b54";
        Assert.Collection(
            _sidecar.Requests,
            r => Assert.Equal((HttpMethod.Put, expected), (r.Method, r.Uri.ToString())),
            r => Assert.Equal((HttpMethod.Delete, expected), (r.Method, r.Uri.ToString())));
    }

    [Fact]
    public async Task ForwardsBorrowingRoutesAsTheSignedInUser()
    {
        var library = Guid.Parse("11111111-1111-1111-1111-111111111111");
        await Controller().GetCatalog(CancellationToken.None);
        await Controller().GetCatalogLibrary(library, null, null, null, CancellationToken.None);
        await Controller().Borrow(Item, CancellationToken.None);
        await Controller().ReturnBorrow(Item, CancellationToken.None);
        await Controller().Keep(Item, CancellationToken.None);
        await Controller().GetBorrow(Item, CancellationToken.None);
        await Controller().GetReceived(Item, CancellationToken.None);
        await Controller().ReturnReceived(Item, CancellationToken.None);

        const string Base = "http://sidecar:8000/plugin/v2/";
        Assert.Collection(
            _sidecar.Requests,
            r => Assert.Equal((HttpMethod.Get, Base + "catalog"), (r.Method, r.Uri.ToString())),
            r => Assert.Equal((HttpMethod.Get, Base + "catalog/11111111111111111111111111111111"), (r.Method, r.Uri.ToString())),
            r => Assert.Equal((HttpMethod.Put, Base + "borrows/d263f472789334cd98fa252dd51d6bd8"), (r.Method, r.Uri.ToString())),
            r => Assert.Equal((HttpMethod.Delete, Base + "borrows/d263f472789334cd98fa252dd51d6bd8"), (r.Method, r.Uri.ToString())),
            r => Assert.Equal((HttpMethod.Put, Base + "borrows/d263f472789334cd98fa252dd51d6bd8/keep"), (r.Method, r.Uri.ToString())),
            r => Assert.Equal((HttpMethod.Get, Base + "borrows/d263f472789334cd98fa252dd51d6bd8"), (r.Method, r.Uri.ToString())),
            r => Assert.Equal((HttpMethod.Get, Base + "received/d263f472789334cd98fa252dd51d6bd8"), (r.Method, r.Uri.ToString())),
            r => Assert.Equal((HttpMethod.Delete, Base + "received/d263f472789334cd98fa252dd51d6bd8"), (r.Method, r.Uri.ToString())));
        Assert.All(_sidecar.Requests, r => Assert.Equal("b96b149793e4425e80278cf422dc3e26", r.UserId));
    }

    [Fact]
    public async Task ForwardsCatalogPagingAndEncodedSearch()
    {
        var library = Guid.Parse("11111111-1111-1111-1111-111111111111");

        await Controller().GetCatalogLibrary(library, "Amélie & co/?#", "50", "25", CancellationToken.None);

        Assert.Equal(
            "http://sidecar:8000/plugin/v2/catalog/11111111111111111111111111111111?search=Am%C3%A9lie%20%26%20co%2F%3F%23&startIndex=50&limit=25",
            _sidecar.Requests.Single().Uri.AbsoluteUri);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{\"code\":\"not_found\",\"message\":\"Not found\"}")]
    [InlineData(HttpStatusCode.NotFound, "{\"code\":\"not_received\",\"message\":\"Not a received item\"}")]
    [InlineData(HttpStatusCode.Forbidden, "{\"code\":\"not_lendable\",\"message\":\"Not lent to you\"}")]
    public async Task PassesBorrowingErrorsThrough(HttpStatusCode status, string body)
    {
        // not_found from a sidecar before 3.0.0 makes the client hide borrowing.
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(status, body));

        var result = Assert.IsType<ContentResult>(await Controller().GetReceived(Item, CancellationToken.None));

        Assert.Equal(((int)status, body), (result.StatusCode, result.Content));
    }

    [Fact]
    public async Task BorrowingRoutesTurnSidecar401Into503()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.Unauthorized, "{\"code\":\"unauthorized\"}"));

        AssertError(await Controller().GetCatalog(CancellationToken.None), 503, ErrorCodes.NotConfigured);
        AssertError(await Controller().Borrow(Item, CancellationToken.None), 503, ErrorCodes.NotConfigured);
    }

    [Fact]
    public async Task BorrowingRoutesRequireAUser()
    {
        AssertError(await Controller(signedIn: false).GetCatalog(CancellationToken.None), 403, ErrorCodes.UserRequired);
        AssertError(await Controller(signedIn: false).ReturnReceived(Item, CancellationToken.None), 403, ErrorCodes.UserRequired);
        Assert.Empty(_sidecar.Requests);
    }

    [Theory]
    [InlineData(nameof(JellyfinShareController.GetCatalog))]
    [InlineData(nameof(JellyfinShareController.GetCatalogLibrary))]
    [InlineData(nameof(JellyfinShareController.Borrow))]
    [InlineData(nameof(JellyfinShareController.ReturnBorrow))]
    [InlineData(nameof(JellyfinShareController.Keep))]
    [InlineData(nameof(JellyfinShareController.GetBorrow))]
    [InlineData(nameof(JellyfinShareController.GetReceived))]
    [InlineData(nameof(JellyfinShareController.ReturnReceived))]
    [InlineData(nameof(JellyfinShareController.GetMe))]
    [InlineData(nameof(JellyfinShareController.PutMyLibraries))]
    [InlineData(nameof(JellyfinShareController.PreviewMyLibraries))]
    [InlineData(nameof(JellyfinShareController.GetMyPreferences))]
    [InlineData(nameof(JellyfinShareController.PutMyPreferences))]
    public void BorrowingRoutesAreForAnyUser(string action)
    {
        var attribute = typeof(JellyfinShareController).GetMethod(action)!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Single();

        Assert.Null(attribute.Policy);
    }

    [Fact]
    public async Task ForwardsPersonalSettingsAsTheSignedInUser()
    {
        const string Libraries = "{\"revision\": 7, \"libraries\": {\"11111111111111111111111111111111\": {\"lend\": true, \"x\": \"Ä\"}}}";
        const string Preferences = "{\"showControls\": false}";

        await Controller().GetMe(CancellationToken.None);
        await Controller(body: Libraries).PutMyLibraries(CancellationToken.None);
        await Controller(body: Libraries).PreviewMyLibraries(CancellationToken.None);
        await Controller().GetMyPreferences(CancellationToken.None);
        await Controller(body: Preferences).PutMyPreferences(CancellationToken.None);

        const string Base = "http://sidecar:8000/plugin/v2/";
        Assert.Collection(
            _sidecar.Requests,
            r => Assert.Equal((HttpMethod.Get, Base + "me", (string?)null), (r.Method, r.Uri.ToString(), r.Body)),
            r => Assert.Equal((HttpMethod.Put, Base + "me/libraries", (string?)Libraries), (r.Method, r.Uri.ToString(), r.Body)),
            r => Assert.Equal((HttpMethod.Post, Base + "me/libraries/preview", (string?)Libraries), (r.Method, r.Uri.ToString(), r.Body)),
            r => Assert.Equal((HttpMethod.Get, Base + "me/preferences", (string?)null), (r.Method, r.Uri.ToString(), r.Body)),
            r => Assert.Equal((HttpMethod.Put, Base + "me/preferences", (string?)Preferences), (r.Method, r.Uri.ToString(), r.Body)));
        Assert.All(_sidecar.Requests, r => Assert.Equal("b96b149793e4425e80278cf422dc3e26", r.UserId));
    }

    [Fact]
    public async Task PersonalSettingsRequireAUser()
    {
        AssertError(await Controller(signedIn: false).GetMe(CancellationToken.None), 403, ErrorCodes.UserRequired);
        AssertError(await Controller(signedIn: false, body: "{}").PutMyLibraries(CancellationToken.None), 403, ErrorCodes.UserRequired);
        AssertError(await Controller(signedIn: false, body: "{}").PutMyPreferences(CancellationToken.None), 403, ErrorCodes.UserRequired);
        Assert.Empty(_sidecar.Requests);
    }

    [Fact]
    public async Task PersonalSettingsBodiesAreBoundedAndUtf8()
    {
        var body = "{\"x\":\"" + new string('a', 1024 * 1024) + "\"}";
        AssertError(await Controller(body: body).PutMyLibraries(CancellationToken.None), 413, ErrorCodes.InvalidRequest);
        AssertError(await Controller(body: body, sendLength: false).PreviewMyLibraries(CancellationToken.None), 413, ErrorCodes.InvalidRequest);
        var controller = Controller();
        controller.Request.Body = new MemoryStream([0x7b, 0xff, 0x7d]);
        AssertError(await controller.PutMyPreferences(CancellationToken.None), 400, ErrorCodes.InvalidRequest);
        Assert.Empty(_sidecar.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{\"code\":\"owner_editing_disabled\",\"message\":\"An administrator turned owner editing off\"}")]
    [InlineData(HttpStatusCode.Forbidden, "{\"code\":\"not_owner\",\"message\":\"You do not own this library\"}")]
    [InlineData(HttpStatusCode.Conflict, "{\"code\":\"conflict\",\"message\":\"The settings changed\"}")]
    [InlineData(HttpStatusCode.NotFound, "{\"code\":\"not_found\",\"message\":\"Not found\"}")]
    public async Task PassesPersonalSettingsErrorsThrough(HttpStatusCode status, string body)
    {
        // not_found: a sidecar before 3.1.0, so the client hides the personal settings.
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(status, body));

        var result = Assert.IsType<ContentResult>(await Controller(body: "{}").PutMyLibraries(CancellationToken.None));

        Assert.Equal(((int)status, body), (result.StatusCode, result.Content));
    }

    [Fact]
    public async Task PersonalSettingsTurnSidecar401Into503()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.Unauthorized, "{\"code\":\"unauthorized\"}"));

        AssertError(await Controller().GetMyPreferences(CancellationToken.None), 503, ErrorCodes.NotConfigured);
    }

    [Fact]
    public async Task PassesSidecarErrorsThrough()
    {
        const string Body = "{\"code\":\"not_owner\",\"message\":\"The item is outside your personal libraries\"}";
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.Forbidden, Body));

        var result = Assert.IsType<ContentResult>(await Controller().GetItem(Item, CancellationToken.None));

        Assert.Equal(403, result.StatusCode);
        Assert.Equal(Body, result.Content);
    }

    [Fact]
    public async Task RejectsRequestsWithoutUser()
    {
        var result = await Controller(signedIn: false).GetItem(Item, CancellationToken.None);

        AssertError(result, 403, ErrorCodes.UserRequired);
        Assert.Empty(_sidecar.Requests);
    }

    [Fact]
    public async Task TurnsSidecar401Into503()
    {
        // A 401 would make Jellyfin Web sign the user out.
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.Unauthorized, "{\"code\":\"unauthorized\"}"));

        AssertError(await Controller().GetItem(Item, CancellationToken.None), 503, ErrorCodes.NotConfigured);
    }

    [Fact]
    public async Task ReportsMissingConfiguration()
    {
        TestPlugin.Configure(c => c.PluginToken = string.Empty);

        AssertError(await Controller().GetItem(Item, CancellationToken.None), 503, ErrorCodes.NotConfigured);
    }

    [Fact]
    public async Task ReportsUnreachableSidecar()
    {
        _sidecar.Respond = (_, _) => throw new HttpRequestException("Connection refused");

        AssertError(await Controller().Share(Item, Recipient, CancellationToken.None), 502, ErrorCodes.SidecarUnavailable);
    }

    [Fact]
    public async Task ReportsNonJsonAnswers()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Text(HttpStatusCode.OK, "<html></html>"));

        AssertError(await Controller().GetItem(Item, CancellationToken.None), 502, ErrorCodes.SidecarUnavailable);
    }

    [Fact]
    public async Task ReportsTimeouts()
    {
        _sidecar.Respond = (_, _) => throw new TaskCanceledException("timed out");

        AssertError(await Controller().Unshare(Item, Recipient, CancellationToken.None), 504, ErrorCodes.SidecarTimeout);
    }

    [Fact]
    public async Task StatusReportsReadySidecar()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.OK, "{\"apiVersion\":2,\"ready\":true}"));

        var status = (await Controller().GetStatus(CancellationToken.None)).Value!;

        Assert.Equal(new SidecarStatus(true, true, 2, null), status);
        Assert.Null(_sidecar.Requests.Single().UserId);
    }

    [Fact]
    public async Task StatusReportsRejectedToken()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(
            FakeSidecar.Json(HttpStatusCode.Unauthorized, "{\"code\":\"unauthorized\",\"message\":\"Invalid plugin token\"}"));

        var status = (await Controller().GetStatus(CancellationToken.None)).Value!;

        Assert.True(status.Reachable);
        Assert.False(status.Ready);
        Assert.Equal("HTTP 401: Invalid plugin token", status.Error);
    }

    [Fact]
    public async Task StatusReportsSidecarNotReady()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.OK, "{\"apiVersion\":2,\"ready\":false}"));

        var status = (await Controller().GetStatus(CancellationToken.None)).Value!;

        Assert.True(status.Reachable);
        Assert.False(status.Ready);
        Assert.NotNull(status.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{\"code\":\"not_found\",\"message\":\"Not found\"}", "Update jellyfin-share to 3.0.0 or later.")]
    [InlineData(HttpStatusCode.Gone, "{\"code\":\"api_version_unsupported\",\"message\":\"Update the plugin\"}", "Update the Jellyfin Share plugin.")]
    [InlineData(HttpStatusCode.OK, "{\"apiVersion\":1,\"ready\":true}", "Update jellyfin-share to 3.0.0 or later.")]
    [InlineData(HttpStatusCode.OK, "{\"apiVersion\":3,\"ready\":true}", "Update the Jellyfin Share plugin.")]
    public async Task StatusSaysWhichSideToUpdate(HttpStatusCode status, string body, string advice)
    {
        // Sidecars before 3.0.0 do not serve /plugin/v2/; later ones may drop v2 with 410.
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(status, body));

        var result = (await Controller().GetStatus(CancellationToken.None)).Value!;

        Assert.True(result.Reachable);
        Assert.False(result.Ready);
        Assert.EndsWith(advice, result.Error, StringComparison.Ordinal);
        Assert.Equal("http://sidecar:8000/plugin/v2/status", _sidecar.Requests.Single().Uri.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "{\"code\":\"already_visible\",\"message\":\"Bob already sees Carol's copy\"}")]
    [InlineData(HttpStatusCode.Gone, "{\"code\":\"api_version_unsupported\",\"message\":\"Update the plugin\"}")]
    [InlineData(HttpStatusCode.Forbidden, "{\"code\":\"not_owner\",\"message\":\"You may not remove this copy\"}")]
    [InlineData(HttpStatusCode.Forbidden, "{\"code\":\"not_keepable\",\"message\":\"This library does not allow keeping\"}")]
    [InlineData(HttpStatusCode.NotFound, "{\"code\":\"item_unavailable\",\"message\":\"No such item\"}")]
    [InlineData(HttpStatusCode.InsufficientStorage, "{\"code\":\"insufficient_space\",\"message\":\"Needs 12 GiB\"}")]
    public async Task PassesV2ErrorsThrough(HttpStatusCode status, string body)
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(status, body));

        foreach (var result in new[]
        {
            await Controller().Share(Item, Recipient, CancellationToken.None),
            await Controller().Borrow(Item, CancellationToken.None),
            await Controller().ReturnBorrow(Item, CancellationToken.None),
            await Controller().Keep(Item, CancellationToken.None),
            await Controller().GetBorrow(Item, CancellationToken.None),
            await Controller().ReturnReceived(Item, CancellationToken.None),
        })
        {
            var content = Assert.IsType<ContentResult>(result);
            Assert.Equal(((int)status, body), (content.StatusCode, content.Content));
        }
    }

    [Fact]
    public async Task StatusReportsUnreachableSidecar()
    {
        _sidecar.Respond = (_, _) => throw new HttpRequestException("Connection refused");

        var status = (await Controller().GetStatus(CancellationToken.None)).Value!;

        Assert.Equal(new SidecarStatus(false, false, null, "Connection refused"), status);
    }

    [Fact]
    public async Task ServesTheClientScript()
    {
        var controller = Controller(signedIn: false);
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Text(HttpStatusCode.OK, "/* client */", "text/javascript"));

        var result = Assert.IsType<FileContentResult>(await controller.GetClientScript(CancellationToken.None));

        Assert.Equal("text/javascript; charset=utf-8", result.ContentType);
        Assert.Equal("/* client */"u8.ToArray(), result.FileContents);
        Assert.Equal("no-cache", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task ClientScriptReports502WhenSidecarIsDown()
    {
        _sidecar.Respond = (_, _) => throw new HttpRequestException("Connection refused");

        var result = Assert.IsType<ContentResult>(await Controller(signedIn: false).GetClientScript(CancellationToken.None));

        Assert.Equal(502, result.StatusCode);
        Assert.Equal("text/javascript; charset=utf-8", result.ContentType);
    }

    [Fact]
    public async Task ForwardsLibrariesReadWithoutUser()
    {
        const string Body = "{\"revision\":7,\"libraries\":[]}";
        var controller = Controller();
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.OK, Body));

        var result = Assert.IsType<ContentResult>(await controller.GetLibraries(CancellationToken.None));

        Assert.Equal((200, Body), (result.StatusCode, result.Content));
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
        var request = _sidecar.Requests.Single();
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("http://sidecar:8000/plugin/v2/libraries", request.Uri.ToString());
        Assert.Null(request.UserId);
        Assert.Null(request.Body);
    }

    [Fact]
    public async Task ForwardsLibrarySettingsUnchanged()
    {
        // Not reformatted or validated: the sidecar checks the body and answers invalid_request itself.
        const string Body = "{\"revision\": 7, \"libraries\": {\"11111111111111111111111111111111\": {\"mode\": \"user\", \"userId\": \"Ä\"}}}";
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.OK, "{\"revision\":8,\"libraries\":[]}"));

        var result = Assert.IsType<ContentResult>(await Controller(body: Body).PutLibraries(CancellationToken.None));

        Assert.Equal((200, "{\"revision\":8,\"libraries\":[]}"), (result.StatusCode, result.Content));
        var request = _sidecar.Requests.Single();
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("http://sidecar:8000/plugin/v2/libraries", request.Uri.ToString());
        Assert.Equal("application/json; charset=utf-8", request.ContentType);
        Assert.Equal(Body, request.Body);
        Assert.Null(request.UserId);
    }

    [Fact]
    public async Task ForwardsLibraryPreviewsUnchanged()
    {
        const string Body = "{\"libraries\": {\"11111111111111111111111111111111\": {\"mode\": \"none\"}}}";
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.OK, "{\"revision\":7,\"libraries\":[]}"));

        var result = Assert.IsType<ContentResult>(await Controller(body: Body).PreviewLibraries(CancellationToken.None));

        Assert.Equal((200, "{\"revision\":7,\"libraries\":[]}"), (result.StatusCode, result.Content));
        var request = _sidecar.Requests.Single();
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://sidecar:8000/plugin/v2/libraries/preview", request.Uri.ToString());
        Assert.Equal(Body, request.Body);
        Assert.Null(request.UserId);
    }

    [Fact]
    public async Task PassesMissingPreviewRouteThrough()
    {
        // Sidecars before 3.0.0: the page then asks to update the sidecar.
        const string Body = "{\"code\":\"not_found\",\"message\":\"Not found\"}";
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.NotFound, Body));

        var result = Assert.IsType<ContentResult>(await Controller(body: "{}").PreviewLibraries(CancellationToken.None));

        Assert.Equal((404, Body), (result.StatusCode, result.Content));
    }

    [Fact]
    public async Task RejectsOversizedPreviews()
    {
        var body = "{\"x\":\"" + new string('a', 1024 * 1024) + "\"}";

        AssertError(await Controller(body: body).PreviewLibraries(CancellationToken.None), 413, ErrorCodes.InvalidRequest);
        Assert.Empty(_sidecar.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "{\"code\":\"conflict\",\"message\":\"The library settings changed\"}")]
    [InlineData(HttpStatusCode.BadRequest, "{\"code\":\"invalid_request\",\"message\":\"Unknown mode\"}")]
    [InlineData(HttpStatusCode.NotFound, "{\"code\":\"not_found\",\"message\":\"Not found\"}")]
    public async Task PassesLibrarySettingsErrorsThrough(HttpStatusCode status, string body)
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(status, body));

        var result = Assert.IsType<ContentResult>(await Controller(body: "{}").PutLibraries(CancellationToken.None));

        Assert.Equal(((int)status, body), (result.StatusCode, result.Content));
    }

    [Fact]
    public async Task LibrariesTurnSidecar401Into503()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.Unauthorized, "{\"code\":\"unauthorized\"}"));

        AssertError(await Controller().GetLibraries(CancellationToken.None), 503, ErrorCodes.NotConfigured);
    }

    [Fact]
    public async Task RejectsOversizedLibrarySettings()
    {
        var body = "{\"revision\":1,\"x\":\"" + new string('a', 1024 * 1024) + "\"}";

        AssertError(await Controller(body: body).PutLibraries(CancellationToken.None), 413, ErrorCodes.InvalidRequest);
        AssertError(await Controller(body: body, sendLength: false).PutLibraries(CancellationToken.None), 413, ErrorCodes.InvalidRequest);
        Assert.Empty(_sidecar.Requests);
    }

    [Fact]
    public async Task RejectsLibrarySettingsThatAreNotUtf8()
    {
        var controller = Controller();
        controller.Request.Body = new MemoryStream([0x7b, 0xff, 0x7d]);

        AssertError(await controller.PutLibraries(CancellationToken.None), 400, ErrorCodes.InvalidRequest);
        Assert.Empty(_sidecar.Requests);
    }

    [Theory]
    [InlineData(nameof(JellyfinShareController.GetStatus))]
    [InlineData(nameof(JellyfinShareController.GetLibraries))]
    [InlineData(nameof(JellyfinShareController.PutLibraries))]
    [InlineData(nameof(JellyfinShareController.PreviewLibraries))]
    public void AdministrativeRoutesRequireElevation(string action)
    {
        var attribute = typeof(JellyfinShareController).GetMethod(action)!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Single();

        Assert.Equal("RequiresElevation", attribute.Policy);
    }

    private static void AssertError(IActionResult result, int status, string code)
    {
        var error = Assert.IsType<ObjectResult>(result);
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(code, Assert.IsType<ShareError>(error.Value).Code);
    }

    private JellyfinShareController Controller(bool signedIn = true, string? body = null, bool sendLength = true)
    {
        Claim[] claims = signedIn ? [new Claim("Jellyfin-UserId", User.ToString())] : [];
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) };
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = sendLength ? bytes.Length : null;
            context.Request.ContentType = "application/json";
        }

        return new JellyfinShareController(new SidecarClient(_sidecar), NullLogger<JellyfinShareController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }
}
