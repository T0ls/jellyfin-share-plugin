using Jellyfin.Plugin.JellyfinShare.Api;
using Jellyfin.Plugin.JellyfinShare.Protection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Jellyfin.Plugin.JellyfinShare.Tests;

/// <summary>
/// A media tree as the sidecar leaves it in symlink mode: alice's show, shared into bob's library as a symlink.
/// </summary>
public sealed class SymlinkShareTree : IDisposable
{
    public SymlinkShareTree()
    {
        Root = Directory.CreateTempSubdirectory("jfs-guard-").FullName;
        Directory.CreateDirectory(Path.Combine(Root, "alice/shows/Show/Season 1"));
        File.WriteAllText(Path.Combine(Root, "alice/shows/Show/Season 1/Show S01E01.mkv"), "x");
        Directory.CreateDirectory(Path.Combine(Root, "bob/shows"));
        File.WriteAllText(Path.Combine(Root, "bob/shows", SharedItemDeletionGuard.ShareMarker), "x");
        Directory.CreateSymbolicLink(Path.Combine(Root, "bob/shows/Show"), Path.Combine(Root, "alice/shows/Show"));
        // A hardlink share is a real folder next to the marker.
        Directory.CreateDirectory(Path.Combine(Root, "bob/shows/Other/Season 1"));
        File.WriteAllText(Path.Combine(Root, "bob/shows/Other/Season 1/Other S01E01.mkv"), "x");
        // A symlink the sidecar did not make: no marker in its folder.
        Directory.CreateDirectory(Path.Combine(Root, "carol/shows"));
        Directory.CreateSymbolicLink(Path.Combine(Root, "carol/shows/Show"), Path.Combine(Root, "alice/shows/Show"));
        // A borrow (sidecar 2.3.0): bob pulled alice's movie. The sidecar records it as a share, so on disk it is
        // the same symlink next to the marker.
        Directory.CreateDirectory(Path.Combine(Root, "alice/movies/Film (2004)"));
        File.WriteAllText(Path.Combine(Root, "alice/movies/Film (2004)/Film (2004).mkv"), "x");
        Directory.CreateDirectory(Path.Combine(Root, "bob/movies"));
        File.WriteAllText(Path.Combine(Root, "bob/movies", SharedItemDeletionGuard.ShareMarker), "x");
        Directory.CreateSymbolicLink(Path.Combine(Root, "bob/movies/Film (2004)"), Path.Combine(Root, "alice/movies/Film (2004)"));
    }

    public string Root { get; }

    public string P(string relative) => Path.Combine(Root, relative);

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

public class DeletionGuardTests : IDisposable
{
    private readonly SymlinkShareTree _tree = new();
    private readonly ILibraryManager _library = Substitute.For<ILibraryManager>();

    public void Dispose()
    {
        _tree.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("bob/shows/Show", true)] // the series: the share symlink itself
    [InlineData("bob/shows/Show/Season 1", true)]
    [InlineData("bob/shows/Show/Season 1/Show S01E01.mkv", true)]
    [InlineData("bob/shows/Show/", true)]
    [InlineData("alice/shows/Show/Season 1/Show S01E01.mkv", false)] // the owner's original
    [InlineData("bob/shows/Other/Season 1/Other S01E01.mkv", false)] // a hardlink share
    [InlineData("carol/shows/Show/Season 1/Show S01E01.mkv", false)] // a symlink without the marker
    [InlineData("bob/shows/Missing/file.mkv", false)]
    [InlineData("bob/movies/Film (2004)", true)] // a borrowed movie folder
    [InlineData("bob/movies/Film (2004)/Film (2004).mkv", true)]
    [InlineData("alice/movies/Film (2004)/Film (2004).mkv", false)] // the lender's original
    public void RecognizesSymlinkShares(string relative, bool expected)
    {
        Assert.Equal(expected, SharedItemDeletionGuard.IsInSymlinkShare(_tree.P(relative)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/path.mkv")]
    public void IgnoresMissingOrRelativePaths(string? path)
    {
        Assert.False(SharedItemDeletionGuard.IsInSymlinkShare(path));
    }

    [Theory]
    [InlineData("Library", "DeleteItem")]
    [InlineData("Image", "DeleteItemImage")]
    [InlineData("Image", "DeleteItemImageByIndex")]
    [InlineData("Subtitle", "DeleteSubtitle")]
    [InlineData("Lyrics", "DeleteLyrics")]
    public async Task RefusesFileDeletionsInSymlinkShares(string controller, string action)
    {
        var id = Item("bob/shows/Show/Season 1/Show S01E01.mkv");

        var (context, called) = await Run(controller, action, new() { ["itemId"] = id });

        Assert.False(called);
        var result = Assert.IsType<ObjectResult>(context.Result);
        Assert.Equal(403, result.StatusCode);
        Assert.Equal(ErrorCodes.SharedItemProtected, Assert.IsType<ShareError>(result.Value).Code);
    }

    [Fact]
    public async Task RefusesDeletingABorrowedItem()
    {
        var (context, called) = await Run("Library", "DeleteItem", new() { ["itemId"] = Item("bob/movies/Film (2004)/Film (2004).mkv") });

        Assert.False(called);
        Assert.Equal(403, Assert.IsType<ObjectResult>(context.Result).StatusCode);
    }

    [Fact]
    public async Task RefusesBulkDeletionsContainingASymlinkShare()
    {
        var ids = new[] { Item("alice/shows/Show/Season 1/Show S01E01.mkv"), Item("bob/shows/Show") };

        var (context, called) = await Run("Library", "DeleteItems", new() { ["ids"] = ids });

        Assert.False(called);
        Assert.Equal(403, Assert.IsType<ObjectResult>(context.Result).StatusCode);
    }

    [Theory]
    [InlineData("alice/shows/Show/Season 1/Show S01E01.mkv")]
    [InlineData("bob/shows/Other/Season 1/Other S01E01.mkv")]
    public async Task AllowsDeletingOtherItems(string relative)
    {
        var (context, called) = await Run("Library", "DeleteItem", new() { ["itemId"] = Item(relative) });

        Assert.True(called);
        Assert.Null(context.Result);
    }

    [Theory]
    [InlineData("UserLibrary", "DeleteUserItemRating")]
    [InlineData("Videos", "DeleteAlternateSources")]
    [InlineData("Library", "GetItem")]
    public async Task IgnoresActionsThatDeleteNoFiles(string controller, string action)
    {
        var (_, called) = await Run(controller, action, new() { ["itemId"] = Item("bob/shows/Show") });

        Assert.True(called);
    }

    [Fact]
    public async Task AllowsUnknownItems()
    {
        var (_, called) = await Run("Library", "DeleteItem", new() { ["itemId"] = Guid.NewGuid() });

        Assert.True(called);
    }

    private Guid Item(string relative)
    {
        var id = Guid.NewGuid();
        _library.GetItemById(id).Returns(new Movie { Id = id, Path = _tree.P(relative) });
        return id;
    }

    private async Task<(ActionExecutingContext Context, bool NextCalled)> Run(
        string controller, string action, Dictionary<string, object?> arguments)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "DELETE";
        var descriptor = new ControllerActionDescriptor { ControllerName = controller, ActionName = action };
        var context = new ActionExecutingContext(
            new ActionContext(httpContext, new RouteData(), descriptor),
            [],
            arguments,
            controller: new object());
        var called = false;
        await new SharedItemDeletionGuard(_library, NullLogger<SharedItemDeletionGuard>.Instance).OnActionExecutionAsync(
            context,
            () =>
            {
                called = true;
                return Task.FromResult(new ActionExecutedContext(context, [], controller: new object()));
            });
        return (context, called);
    }
}
