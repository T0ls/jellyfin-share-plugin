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
}
