using System;
using System.Threading.Tasks;
using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller.Events;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.JellyfinShare.Sidecar;

/// <summary>
/// Installs <see cref="LibraryApiWatcher"/> ahead of Jellyfin's own pipeline.
/// </summary>
public sealed class LibraryApiWatcherStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<LibraryApiWatcher>();
            next(app);
        };
    }
}

/// <summary>
/// Requests a sidecar refresh after a library is added, removed, renamed, or has its folders or options changed.
/// </summary>
/// <remarks>
/// Jellyfin raises no event for these changes: removing a library deletes its item without ItemRemoved.
/// They all go through /Library/VirtualFolders (Dashboard and startup wizard alike), so a successful POST or
/// DELETE there is the signal.
/// </remarks>
public sealed class LibraryApiWatcher
{
    private const string LibraryRoute = "/Library/VirtualFolders";

    private readonly RequestDelegate _next;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryApiWatcher"/> class.
    /// </summary>
    /// <param name="next">The next middleware.</param>
    public LibraryApiWatcher(RequestDelegate next)
    {
        _next = next;
    }

    /// <summary>
    /// Passes the request on, then schedules a refresh if it changed libraries.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="scheduler">Sends refresh requests to the sidecar.</param>
    /// <returns>A task that completes with the response.</returns>
    public async Task InvokeAsync(HttpContext context, SidecarRefreshScheduler scheduler)
    {
        await _next(context).ConfigureAwait(false);

        var request = context.Request;
        if ((HttpMethods.IsPost(request.Method) || HttpMethods.IsDelete(request.Method))
            && context.Response.StatusCode is >= 200 and < 300
            && request.Path.Value?.Contains(LibraryRoute, StringComparison.OrdinalIgnoreCase) == true)
        {
            scheduler.Request($"libraries changed ({request.Method} {request.Path.Value})");
        }
    }
}

/// <summary>
/// Requests a sidecar refresh when a user is created, deleted, or updated. Updates include changes to the
/// user's library access.
/// </summary>
public sealed class UserChangeListener :
    IEventConsumer<UserCreatedEventArgs>,
    IEventConsumer<UserDeletedEventArgs>,
    IEventConsumer<UserUpdatedEventArgs>
{
    private readonly SidecarRefreshScheduler _scheduler;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserChangeListener"/> class.
    /// </summary>
    /// <param name="scheduler">Sends refresh requests to the sidecar.</param>
    public UserChangeListener(SidecarRefreshScheduler scheduler)
    {
        _scheduler = scheduler;
    }

    /// <inheritdoc />
    public Task OnEvent(UserCreatedEventArgs eventArgs)
    {
        _scheduler.Request($"user \"{eventArgs.Argument.Username}\" created");
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task OnEvent(UserDeletedEventArgs eventArgs)
    {
        _scheduler.UserDeleted(eventArgs.Argument.Id, eventArgs.Argument.Username);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task OnEvent(UserUpdatedEventArgs eventArgs)
    {
        _scheduler.Request($"user \"{eventArgs.Argument.Username}\" updated");
        return Task.CompletedTask;
    }
}
