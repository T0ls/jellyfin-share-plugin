using System.Net;
using Jellyfin.Plugin.JellyfinShare.Sidecar;
using Xunit;

namespace Jellyfin.Plugin.JellyfinShare.Tests;

public class SidecarClientTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private readonly FakeSidecar _sidecar = new();
    private readonly SidecarClient _client;

    public SidecarClientTests()
    {
        TestPlugin.Configure();
        _client = new SidecarClient(_sidecar);
    }

    [Theory]
    [InlineData("http://sidecar:8000", "http://sidecar:8000/plugin/v1/status")]
    [InlineData("http://sidecar:8000/", "http://sidecar:8000/plugin/v1/status")]
    [InlineData("http://host/share", "http://host/share/plugin/v1/status")]
    [InlineData("https://host/share/", "https://host/share/plugin/v1/status")]
    public async Task KeepsTheBasePath(string sidecarUrl, string expected)
    {
        TestPlugin.Configure(c => c.SidecarUrl = sidecarUrl);

        await _client.SendAsync(HttpMethod.Get, "status", null, Timeout, CancellationToken.None);

        Assert.Equal(expected, _sidecar.Requests.Single().Uri.ToString());
    }

    [Fact]
    public async Task SendsTokenAndUserIdInCompactForm()
    {
        var user = Guid.Parse("b96b1497-93e4-425e-8027-8cf422dc3e26");

        await _client.SendAsync(HttpMethod.Get, "items/x", user, Timeout, CancellationToken.None);

        var request = _sidecar.Requests.Single();
        Assert.Equal("Bearer " + TestPlugin.Token, request.Authorization);
        Assert.Equal("b96b149793e4425e80278cf422dc3e26", request.UserId);
    }

    [Fact]
    public async Task OmitsUserIdWithoutUser()
    {
        await _client.SendAsync(HttpMethod.Get, "status", null, Timeout, CancellationToken.None);

        Assert.Null(_sidecar.Requests.Single().UserId);
    }

    [Fact]
    public async Task SendsJsonBodyOnlyWhenGiven()
    {
        await _client.SendAsync(HttpMethod.Put, "libraries", null, "{\"revision\":1}", Timeout, CancellationToken.None);
        await _client.SendAsync(HttpMethod.Post, "refresh", null, Timeout, CancellationToken.None);

        Assert.Collection(
            _sidecar.Requests,
            r => Assert.Equal(("application/json; charset=utf-8", "{\"revision\":1}"), (r.ContentType, r.Body)),
            r => Assert.Equal((null, null), (r.ContentType, r.Body)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789abcdef0123456789abcde")] // 31 characters
    [InlineData("0123456789abcdef 0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef\r\nX-Injected: 1")]
    [InlineData("0123456789abcdef0123456789abcdef\"")]
    public async Task RejectsInvalidTokensWithoutCalling(string token)
    {
        TestPlugin.Configure(c => c.PluginToken = token);

        var ex = await Assert.ThrowsAsync<SidecarException>(
            () => _client.SendAsync(HttpMethod.Get, "status", null, Timeout, CancellationToken.None));

        Assert.Equal(SidecarFailure.NotConfigured, ex.Failure);
        Assert.Empty(_sidecar.Requests);
    }

    [Fact]
    public async Task AcceptsEveryAllowedTokenCharacter()
    {
        TestPlugin.Configure(c => c.PluginToken = "AZaz09._~+/=-" + new string('x', 499));

        await _client.SendAsync(HttpMethod.Get, "status", null, Timeout, CancellationToken.None);

        Assert.Single(_sidecar.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("ftp://sidecar:8000")]
    [InlineData("http://sidecar:8000/?x=1")]
    [InlineData("http://sidecar:8000/#x")]
    public async Task RejectsInvalidUrls(string url)
    {
        TestPlugin.Configure(c => c.SidecarUrl = url);

        var ex = await Assert.ThrowsAsync<SidecarException>(
            () => _client.SendAsync(HttpMethod.Get, "status", null, Timeout, CancellationToken.None));

        Assert.Equal(SidecarFailure.NotConfigured, ex.Failure);
    }

    [Fact]
    public async Task ReturnsJsonBodyAndStatus()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.Forbidden, "{\"code\":\"not_owner\"}"));

        var response = await _client.SendAsync(HttpMethod.Get, "items/x", Guid.NewGuid(), Timeout, CancellationToken.None);

        Assert.Equal(403, response.StatusCode);
        Assert.Equal("{\"code\":\"not_owner\"}", response.JsonBody);
    }

    [Fact]
    public async Task DropsNonJsonBodies()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Text(HttpStatusCode.BadGateway, "<html>proxy error</html>"));

        var response = await _client.SendAsync(HttpMethod.Get, "status", null, Timeout, CancellationToken.None);

        Assert.Equal(502, response.StatusCode);
        Assert.Null(response.JsonBody);
    }

    [Fact]
    public async Task ReportsConnectionErrorsAsUnreachable()
    {
        _sidecar.Respond = (_, _) => throw new HttpRequestException("Connection refused");

        var ex = await Assert.ThrowsAsync<SidecarException>(
            () => _client.SendAsync(HttpMethod.Get, "status", null, Timeout, CancellationToken.None));

        Assert.Equal(SidecarFailure.Unreachable, ex.Failure);
    }

    [Fact]
    public async Task ReportsTimeouts()
    {
        _sidecar.Respond = async (_, token) =>
        {
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };

        var ex = await Assert.ThrowsAsync<SidecarException>(
            () => _client.SendAsync(HttpMethod.Get, "status", null, TimeSpan.FromMilliseconds(100), CancellationToken.None));

        Assert.Equal(SidecarFailure.Timeout, ex.Failure);
    }

    [Fact]
    public async Task LetsCallerCancellationThrough()
    {
        using var cancel = new CancellationTokenSource();
        _sidecar.Respond = async (_, token) =>
        {
            await cancel.CancelAsync();
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _client.SendAsync(HttpMethod.Get, "status", null, Timeout, cancel.Token));
    }

    [Fact]
    public async Task FetchesTheClientScriptWithoutToken()
    {
        TestPlugin.Configure(c => c.SidecarUrl = "http://host/share");
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Text(HttpStatusCode.OK, "/* client */", "text/javascript"));

        var script = await _client.GetClientScriptAsync(CancellationToken.None);

        Assert.Equal("/* client */"u8.ToArray(), script);
        var request = _sidecar.Requests.Single();
        Assert.Equal("http://host/share/jellyfin-share/client.js", request.Uri.ToString());
        Assert.Null(request.Authorization);
    }

    [Fact]
    public async Task ClientScriptWorksWithoutToken()
    {
        TestPlugin.Configure(c => c.PluginToken = string.Empty);

        await _client.GetClientScriptAsync(CancellationToken.None);

        Assert.Single(_sidecar.Requests);
    }

    [Fact]
    public async Task ClientScriptErrorsAreUnreachable()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Text(HttpStatusCode.NotFound, "not found"));

        var ex = await Assert.ThrowsAsync<SidecarException>(() => _client.GetClientScriptAsync(CancellationToken.None));

        Assert.Equal(SidecarFailure.Unreachable, ex.Failure);
    }
}
