using System.IO.Compression;
using System.Net;
using System.Text;
using Jellyfin.Plugin.JellyfinShare.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Jellyfin.Plugin.JellyfinShare.Tests;

public sealed class WebClientInjectionTests : IAsyncLifetime
{
    private const string Page = "<!DOCTYPE html><html><head></head><body><div id=\"app\"></div></body></html>";
    private const string Tag = "<script defer src=\"../JellyfinShare/client.js\"></script>";

    private readonly List<IHeaderDictionary> _seenHeaders = [];
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        TestPlugin.Configure();
        _host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services => services.AddLogging())
                .Configure(app =>
                {
                    app.UseMiddleware<WebClientInjectionMiddleware>();
                    app.Run(FakeStaticFiles);
                }))
            .StartAsync();
        _client = _host.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    [Theory]
    [InlineData("<body></body>", "<body>" + Tag + "</body>")]
    [InlineData("<BODY></BODY>", "<BODY>" + Tag + "</BODY>")]
    [InlineData("<p>no body end</p>", "<p>no body end</p>")]
    [InlineData("<body>" + Tag + "</body>", "<body>" + Tag + "</body>")]
    public void InjectsOnceBeforeTheLastBodyEnd(string html, string expected)
    {
        Assert.Equal(expected, Encoding.UTF8.GetString(WebClientInjectionMiddleware.Inject(Encoding.UTF8.GetBytes(html))));
    }

    [Fact]
    public void RejectsInvalidUtf8()
    {
        Assert.Throws<DecoderFallbackException>(() => WebClientInjectionMiddleware.Inject([0x3c, 0xff, 0x3e]));
    }

    [Theory]
    [InlineData("/web/")]
    [InlineData("/web/index.html")]
    [InlineData("/jf/web/")]
    [InlineData("/jf/WEB/INDEX.HTML")]
    public async Task InjectsIntoTheIndexPage(string path)
    {
        using var response = await _client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Page.Replace("</body>", Tag + "</body>", StringComparison.Ordinal), body);
        Assert.Equal(Encoding.UTF8.GetByteCount(body), response.Content.Headers.ContentLength);
        Assert.Null(response.Headers.ETag);
        Assert.Null(response.Content.Headers.LastModified);
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task AsksForTheFullUncompressedFile()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/web/index.html");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, br");
        request.Headers.TryAddWithoutValidation("If-None-Match", "\"original\"");
        request.Headers.TryAddWithoutValidation("If-Modified-Since", "Mon, 01 Jan 2024 00:00:00 GMT");
        request.Headers.TryAddWithoutValidation("Range", "bytes=0-10");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(response.Content.Headers.ContentEncoding.FirstOrDefault());
        Assert.Contains(Tag, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var seen = Assert.Single(_seenHeaders);
        Assert.False(seen.ContainsKey("Accept-Encoding"));
        Assert.False(seen.ContainsKey("If-None-Match"));
        Assert.False(seen.ContainsKey("If-Modified-Since"));
        Assert.False(seen.ContainsKey("Range"));
    }

    [Fact]
    public async Task LeavesOtherFilesAlone()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/web/main.js");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");

        using var response = await _client.SendAsync(request);

        Assert.Equal("gzip", response.Content.Headers.ContentEncoding.Single());
        Assert.Equal("\"original\"", response.Headers.ETag?.Tag);
        Assert.True(Assert.Single(_seenHeaders).ContainsKey("Accept-Encoding"));
    }

    [Fact]
    public async Task LeavesTheIndexAloneWhenDisabled()
    {
        TestPlugin.Configure(c => c.InjectWebClient = false);

        using var response = await _client.GetAsync("/web/index.html");

        Assert.Equal(Page, await response.Content.ReadAsStringAsync());
        Assert.Equal("\"original\"", response.Headers.ETag?.Tag);
    }

    [Fact]
    public async Task PassesErrorsThrough()
    {
        using var response = await _client.GetAsync("/missing/web/index.html");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not found", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task IgnoresOtherMethods()
    {
        using var response = await _client.PostAsync("/web/index.html", null);

        Assert.DoesNotContain(Tag, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // Behaves like Jellyfin's static files: gzip when asked, validators, 304 on a matching ETag.
    private async Task FakeStaticFiles(HttpContext context)
    {
        var request = context.Request;
        _seenHeaders.Add(new HeaderDictionary(request.Headers.ToDictionary(h => h.Key, h => h.Value)));
        var path = request.Path.Value!;
        if (path.StartsWith("/missing", StringComparison.Ordinal))
        {
            context.Response.StatusCode = 404;
            await context.Response.WriteAsync("not found");
            return;
        }

        var isJs = path.EndsWith(".js", StringComparison.Ordinal);
        context.Response.Headers.ETag = "\"original\"";
        context.Response.Headers.LastModified = "Mon, 01 Jan 2024 00:00:00 GMT";
        if (request.Headers.IfNoneMatch == "\"original\"")
        {
            context.Response.StatusCode = 304;
            return;
        }

        context.Response.ContentType = isJs ? "text/javascript" : "text/html";
        var bytes = Encoding.UTF8.GetBytes(isJs ? "console.log(1);" : Page);
        if (request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.Ordinal))
        {
            using var compressed = new MemoryStream();
            await using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                await gzip.WriteAsync(bytes);
            }

            bytes = compressed.ToArray();
            context.Response.Headers.ContentEncoding = "gzip";
        }

        await context.Response.Body.WriteAsync(bytes);
    }
}
