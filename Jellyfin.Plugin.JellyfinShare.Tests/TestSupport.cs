using System.Net;
using System.Text;
using Jellyfin.Plugin.JellyfinShare.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using NSubstitute;
using Xunit;

// Tests share the static Plugin.Instance and its configuration.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Jellyfin.Plugin.JellyfinShare.Tests;

/// <summary>
/// A plugin instance with in-memory configuration, as Plugin.Instance.
/// </summary>
internal static class TestPlugin
{
    public const string Token = "0123456789abcdef0123456789abcdef";

    private static readonly Lock _lock = new();
    private static Plugin? _plugin;

    /// <summary>Sets a valid configuration, then applies <paramref name="edit"/>.</summary>
    public static PluginConfiguration Configure(Action<PluginConfiguration>? edit = null)
    {
        lock (_lock)
        {
            if (_plugin is null)
            {
                var dir = Path.Combine(Path.GetTempPath(), "jfs-plugin-tests-" + Guid.NewGuid().ToString("N"));
                var paths = Substitute.For<IApplicationPaths>();
                paths.PluginsPath.Returns(dir);
                paths.PluginConfigurationsPath.Returns(dir);
                _plugin = new Plugin(paths, Substitute.For<IXmlSerializer>());
            }
        }

        var config = new PluginConfiguration { SidecarUrl = "http://sidecar:8000", PluginToken = Token };
        edit?.Invoke(config);
        _plugin.UpdateConfiguration(config);
        return config;
    }
}

/// <summary>
/// A request as the fake handler saw it.
/// </summary>
internal sealed record SeenRequest(
    HttpMethod Method,
    Uri Uri,
    string? Authorization,
    string? UserId,
    string? ContentType = null,
    string? Body = null);

/// <summary>
/// Answers HTTP requests with a function and records them.
/// </summary>
internal sealed class FakeSidecar : HttpMessageHandler, IHttpClientFactory
{
    private readonly List<SeenRequest> _requests = [];

    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
        (_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{}"));

    public IReadOnlyList<SeenRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Text(HttpStatusCode status, string body, string mediaType = "text/html")
        => new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_requests)
        {
            _requests.Add(new SeenRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues("X-Jellyfin-User-Id", out var values) ? values.Single() : null,
                request.Content?.Headers.ContentType?.ToString(),
                body));
        }

        return await Respond(request, cancellationToken);
    }
}

internal static class Eventually
{
    /// <summary>Waits until <paramref name="condition"/> holds, or fails after <paramref name="timeoutMs"/>.</summary>
    public static async Task True(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        for (var end = DateTime.UtcNow.AddMilliseconds(timeoutMs); DateTime.UtcNow < end; await Task.Delay(10))
        {
            if (condition())
            {
                return;
            }
        }

        Assert.Fail("Timed out waiting for " + what);
    }
}
