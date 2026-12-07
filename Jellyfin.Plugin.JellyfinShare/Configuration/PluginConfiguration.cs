using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.JellyfinShare.Configuration;

/// <summary>
/// Settings edited on the plugin's Dashboard page.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets the sidecar's internal base URL, as reached from the Jellyfin server.
    /// </summary>
    public string SidecarUrl { get; set; } = "http://jellyfin-share:8000";

    /// <summary>
    /// Gets or sets the token shared with the sidecar, equal to its PLUGIN_TOKEN.
    /// </summary>
    public string PluginToken { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether Jellyfin Web loads the sharing client automatically.
    /// </summary>
    public bool InjectWebClient { get; set; } = true;
}
