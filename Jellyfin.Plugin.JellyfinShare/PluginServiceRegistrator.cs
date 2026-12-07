using Jellyfin.Plugin.JellyfinShare.Sidecar;
using Jellyfin.Plugin.JellyfinShare.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.JellyfinShare;

/// <summary>
/// Registers the plugin's services with Jellyfin.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<SidecarClient>();
        serviceCollection.AddTransient<IStartupFilter, WebClientInjectionStartupFilter>();
    }
}
