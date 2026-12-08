using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinShare.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinShare.Protection;

/// <summary>
/// Refuses API requests that delete files of an item reached through a symlink share.
/// </summary>
/// <remarks>
/// <para>
/// In symlink mode the sidecar shares an entry as a symlink in the recipient's library folder, pointing into the
/// owner's folder. If Jellyfin can write to media and a user may delete media, deleting such an item, for example
/// an episode, deletes the owner's original file through the link. Mounting media read-only for Jellyfin, as
/// recommended, makes that deletion fail anyway; this filter keeps other setups safe too.
/// </para>
/// <para>
/// It runs as a global MVC filter, after Jellyfin's authentication and authorization, on the Jellyfin actions
/// that delete media files: items, images, subtitles and lyrics (<see cref="FileDeletingActions"/>). Other
/// requests on shared items, such as favorites or played state, are not affected. It only reads path attributes
/// and never writes to media. Shares made with hardlinks are not affected: deleting them removes only the
/// recipient's copy.
/// </para>
/// </remarks>
public sealed class SharedItemDeletionGuard : IAsyncActionFilter
{
    /// <summary>
    /// The file the sidecar places in every library folder that receives shares.
    /// </summary>
    public const string ShareMarker = ".jellyfin-share";

    /// <summary>
    /// Jellyfin 12.4 API actions that delete media files, as (controller, action).
    /// </summary>
    internal static readonly IReadOnlySet<(string Controller, string Action)> FileDeletingActions = new HashSet<(string, string)>
    {
        ("Library", "DeleteItem"),
        ("Library", "DeleteItems"),
        ("Image", "DeleteItemImage"),
        ("Image", "DeleteItemImageByIndex"),
        ("Subtitle", "DeleteSubtitle"),
        ("Lyrics", "DeleteLyrics"),
    };

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<SharedItemDeletionGuard> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharedItemDeletionGuard"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{T}"/> interface.</param>
    public SharedItemDeletionGuard(ILibraryManager libraryManager, ILogger<SharedItemDeletionGuard> logger)
    {
        _libraryManager = libraryManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        if (context.ActionDescriptor is not ControllerActionDescriptor action
            || !FileDeletingActions.Contains((action.ControllerName, action.ActionName)))
        {
            return next();
        }

        foreach (var itemId in ItemIds(context.ActionArguments))
        {
            var path = _libraryManager.GetItemById(itemId)?.Path;
            if (IsInSymlinkShare(path))
            {
                _logger.LogWarning(
                    "Jellyfin Share: refused {Method} {Path}: {ItemPath} is shared through a symlink, so deleting it would delete the owner's files",
                    context.HttpContext.Request.Method,
                    context.HttpContext.Request.Path.Value,
                    path);
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                context.Result = new ObjectResult(new ShareError(
                    ErrorCodes.SharedItemProtected,
                    "This item was shared with you and links to its owner's files, so it cannot be deleted here. Ask its owner to stop sharing it."))
                {
                    StatusCode = StatusCodes.Status403Forbidden,
                };
                return Task.CompletedTask;
            }
        }

        return next();
    }

    /// <summary>
    /// Returns the item IDs among an action's arguments: <c>itemId</c>, and every ID in <c>ids</c>.
    /// </summary>
    /// <param name="arguments">The bound action arguments.</param>
    /// <returns>The IDs, without empty ones.</returns>
    internal static IEnumerable<Guid> ItemIds(IDictionary<string, object?> arguments)
    {
        foreach (var (name, value) in arguments)
        {
            if (string.Equals(name, "itemId", StringComparison.OrdinalIgnoreCase) && value is Guid id && id != Guid.Empty)
            {
                yield return id;
            }
            else if (string.Equals(name, "ids", StringComparison.OrdinalIgnoreCase) && value is IEnumerable<Guid> ids)
            {
                foreach (var each in ids.Where(each => each != Guid.Empty))
                {
                    yield return each;
                }
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> is, or lies below, a symlink in a folder that holds the share marker: a
    /// share the sidecar made with a symlink.
    /// </summary>
    /// <param name="path">An absolute path, as Jellyfin stores it.</param>
    /// <returns>True for paths inside a symlink share.</returns>
    internal static bool IsInSymlinkShare(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path))
        {
            return false;
        }

        try
        {
            var current = Path.TrimEndingDirectorySeparator(path);
            for (var parent = Path.GetDirectoryName(current); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(current))
            {
                if (new FileInfo(current).LinkTarget is not null && File.Exists(Path.Combine(parent, ShareMarker)))
                {
                    return true;
                }

                current = parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable paths cannot be checked. Jellyfin cannot delete them either.
            return false;
        }

        return false;
    }
}
