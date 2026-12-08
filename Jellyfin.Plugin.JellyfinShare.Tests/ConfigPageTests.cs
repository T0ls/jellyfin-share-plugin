using Xunit;

namespace Jellyfin.Plugin.JellyfinShare.Tests;

public class ConfigPageTests
{
    [Fact]
    public void HasNoTranslationPlaceholders()
    {
        // Jellyfin Web replaces ${...} in plugin pages with translations, which breaks JavaScript template literals.
        TestPlugin.Configure();
        var page = Plugin.Instance!.GetPages().Single();
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath)!;
        var html = new StreamReader(stream).ReadToEnd();

        Assert.Contains("JellyfinShareLibrariesForm", html, StringComparison.Ordinal);
        Assert.DoesNotContain("${", html, StringComparison.Ordinal);
    }

    [Fact]
    public void KeepsStylesInsideThePageElement()
    {
        // Jellyfin Web loads only the data-role="page" element of a plugin page; styles in the head are dropped.
        TestPlugin.Configure();
        var page = Plugin.Instance!.GetPages().Single();
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath)!;
        var html = new StreamReader(stream).ReadToEnd();

        var pageStart = html.IndexOf("data-role=\"page\"", StringComparison.Ordinal);
        var style = html.IndexOf("<style", StringComparison.Ordinal);
        Assert.True(pageStart >= 0 && style > pageStart, "The <style> element must be inside the page element.");
    }
}
