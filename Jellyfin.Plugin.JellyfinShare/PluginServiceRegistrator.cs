using Jellyfin.Plugin.JellyfinShare.Protection;
using Jellyfin.Plugin.JellyfinShare.Sidecar;
using Jellyfin.Plugin.JellyfinShare.Web;
using Jellyfin.Data.Events.Users;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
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

        // Tell the sidecar about user and library changes instead of waiting for its periodic re-read.
        serviceCollection.AddSingleton<SidecarRefreshScheduler>();
        serviceCollection.AddTransient<IStartupFilter, LibraryApiWatcherStartupFilter>();
        serviceCollection.AddScoped<IEventConsumer<UserCreatedEventArgs>, UserChangeListener>();
        serviceCollection.AddScoped<IEventConsumer<UserDeletedEventArgs>, UserChangeListener>();
        serviceCollection.AddScoped<IEventConsumer<UserUpdatedEventArgs>, UserChangeListener>();
        serviceCollection.AddTransient<IStartupFilter, WebClientInjectionStartupFilter>();

        // Keep deletions in Jellyfin from reaching owners' files through symlink shares.
        serviceCollection.AddSingleton<SharedItemDeletionGuard>();
        serviceCollection.Configure<MvcOptions>(options => options.Filters.AddService<SharedItemDeletionGuard>());
    }
}
