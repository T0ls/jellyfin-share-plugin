using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.JellyfinShare.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.JellyfinShare;

/// <summary>
/// Connects Jellyfin to the jellyfin-share sidecar.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    /// <param name="xmlSerializer">Instance of the <see cref="IXmlSerializer"/> interface.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <inheritdoc />
    public override string Name => "Jellyfin Share";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("6462b145-a660-4ca1-befb-dc8eaf087c9c");

    /// <inheritdoc />
    public override string Description => "Share movies and series between personal libraries through the jellyfin-share sidecar.";

    /// <summary>
    /// Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}.Configuration.configPage.html",
                    GetType().Namespace),
                // Listed in the dashboard sidebar under Plugins.
                EnableInMainMenu = true,
                MenuIcon = "share"
            }
        ];
    }
}
