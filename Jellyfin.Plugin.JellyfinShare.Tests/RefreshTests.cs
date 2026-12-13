using System.Net;
using Jellyfin.Plugin.JellyfinShare.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.JellyfinShare.Tests;

public sealed class RefreshTests : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(100);

    private readonly FakeSidecar _sidecar = new();
    private readonly SidecarRefreshScheduler _scheduler;

    public RefreshTests()
    {
        TestPlugin.Configure();
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.Accepted, "{\"accepted\":true}"));
        _scheduler = Scheduler(TimeSpan.FromHours(1));
    }

    private int Calls => _sidecar.Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/plugin/v2/refresh");

    public void Dispose() => _scheduler.Dispose();

    [Fact]
    public async Task CoalescesABurstIntoOneCall()
    {
        for (var i = 0; i < 5; i++)
        {
            _scheduler.Request("test");
        }

        await Eventually.True(() => Calls == 1, "a refresh call");
        await Task.Delay(Debounce * 3);
        Assert.Equal(1, Calls);
        var request = _sidecar.Requests.Single();
        Assert.Equal("Bearer " + TestPlugin.Token, request.Authorization);
        Assert.Null(request.UserId);
    }

    [Fact]
    public async Task UserDeletedTellsTheSidecarAndRefreshes()
    {
        var userId = Guid.Parse("20809e63-b8de-4546-9000-aaaa71a6da06");
        _scheduler.UserDeleted(userId, "bob");

        await Eventually.True(() => Calls == 1, "a refresh call");
        var deleted = _sidecar.Requests.Single(r => r.Uri.AbsolutePath != "/plugin/v2/refresh");
        Assert.Equal(HttpMethod.Post, deleted.Method);
        Assert.Equal("/plugin/v2/users/20809e63b8de45469000aaaa71a6da06/deleted", deleted.Uri.AbsolutePath);
        Assert.Equal("Bearer " + TestPlugin.Token, deleted.Authorization);
        Assert.Null(deleted.UserId);
    }

    [Fact]
    public async Task UserDeletedStillRefreshesAnOlderSidecar()
    {
        _sidecar.Respond = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/deleted", StringComparison.Ordinal)
            ? FakeSidecar.Json(HttpStatusCode.NotFound, "{\"code\":\"not_found\",\"message\":\"Not found\"}")
            : FakeSidecar.Json(HttpStatusCode.Accepted, "{\"accepted\":true}"));
        _scheduler.UserDeleted(Guid.NewGuid(), "bob");

        await Eventually.True(() => Calls == 1, "a refresh call");
    }

    [Fact]
    public async Task SendsAtTheLatestAfterMaxDelay()
    {
        using var scheduler = Scheduler(TimeSpan.FromHours(1), debounce: TimeSpan.FromMilliseconds(200), maxDelay: TimeSpan.FromMilliseconds(300));
        var end = DateTime.UtcNow.AddMilliseconds(800);
        while (DateTime.UtcNow < end && Calls == 0)
        {
            scheduler.Request("continuous changes");
            await Task.Delay(50);
        }

        Assert.True(Calls >= 1, "changes every 50 ms must not postpone the refresh forever");
    }

    [Fact]
    public async Task ChangesDuringACallCauseExactlyOneMore()
    {
        var release = new TaskCompletionSource();
        _sidecar.Respond = async (_, _) =>
        {
            await release.Task;
            return FakeSidecar.Json(HttpStatusCode.Accepted, "{}");
        };

        _scheduler.Request("first");
        await Eventually.True(() => Calls == 1, "the first call");
        _scheduler.Request("during the call");
        await Task.Delay(Debounce * 2);
        _scheduler.Request("still during the call");
        await Task.Delay(Debounce * 2);
        Assert.Equal(1, Calls);

        release.SetResult();
        await Eventually.True(() => Calls == 2, "one more call");
        await Task.Delay(Debounce * 3);
        Assert.Equal(2, Calls);
    }

    [Fact]
    public async Task StopsCallingAnOlderSidecarUntilSettingsChange()
    {
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.NotFound, "{\"code\":\"not_found\"}"));

        _scheduler.Request("first");
        await Eventually.True(() => Calls == 1, "the first call");
        _scheduler.Request("second");
        await Task.Delay(Debounce * 3);
        Assert.Equal(1, Calls);

        TestPlugin.Configure(c => c.SidecarUrl = "http://new-sidecar:8000");
        _scheduler.Request("after the settings changed");
        await Eventually.True(() => Calls == 2, "a call with the new settings");
    }

    [Fact]
    public async Task RetriesAnOlderSidecarLater()
    {
        using var scheduler = Scheduler(unsupportedRetry: TimeSpan.FromMilliseconds(300));
        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.NotFound, "{\"code\":\"not_found\"}"));

        scheduler.Request("first");
        await Eventually.True(() => Calls == 1, "the first call");
        await Task.Delay(400);
        scheduler.Request("after the retry time");
        await Eventually.True(() => Calls == 2, "a retry");
    }

    [Fact]
    public async Task SkipsCallsWithoutConfiguration()
    {
        TestPlugin.Configure(c => c.PluginToken = string.Empty);

        _scheduler.Request("test");
        await Task.Delay(Debounce * 3);

        Assert.Empty(_sidecar.Requests);
    }

    [Fact]
    public async Task SurvivesAnUnreachableSidecar()
    {
        _sidecar.Respond = (_, _) => throw new HttpRequestException("Connection refused");
        _scheduler.Request("first");
        await Eventually.True(() => Calls == 1, "the first call");

        _sidecar.Respond = (_, _) => Task.FromResult(FakeSidecar.Json(HttpStatusCode.Accepted, "{}"));
        _scheduler.Request("second");
        await Eventually.True(() => Calls == 2, "a later call");
    }

    [Theory]
    [InlineData("POST", "/Library/VirtualFolders", 204, true)]
    [InlineData("DELETE", "/Library/VirtualFolders", 204, true)]
    [InlineData("POST", "/jf/Library/VirtualFolders/Paths", 204, true)]
    [InlineData("POST", "/library/virtualfolders/name", 204, true)]
    [InlineData("GET", "/Library/VirtualFolders", 200, false)]
    [InlineData("POST", "/Library/VirtualFolders", 400, false)]
    [InlineData("POST", "/Library/Refresh", 204, false)]
    [InlineData("POST", "/Users/New", 200, false)]
    public async Task WatchesLibraryChangesInTheApi(string method, string path, int status, bool refresh)
    {
        using var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services => services.AddSingleton(_scheduler))
                .Configure(app =>
                {
                    app.UseMiddleware<LibraryApiWatcher>();
                    app.Run(context =>
                    {
                        context.Response.StatusCode = status;
                        return Task.CompletedTask;
                    });
                }))
            .StartAsync();
        using var client = host.GetTestClient();

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.Equal(status, (int)response.StatusCode);
        if (refresh)
        {
            await Eventually.True(() => Calls == 1, "a refresh call");
        }
        else
        {
            await Task.Delay(Debounce * 3);
            Assert.Equal(0, Calls);
        }

        await host.StopAsync();
    }

    private SidecarRefreshScheduler Scheduler(TimeSpan? unsupportedRetry = null, TimeSpan? debounce = null, TimeSpan? maxDelay = null)
        => new(
            new SidecarClient(_sidecar),
            NullLogger<SidecarRefreshScheduler>.Instance,
            debounce ?? Debounce,
            maxDelay ?? TimeSpan.FromSeconds(5),
            unsupportedRetry ?? TimeSpan.FromHours(1));
}
