using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace StrmLocalPathFix;

/// <summary>
/// Registers <see cref="StrmFixService"/> with the server's dependency injection container.
/// </summary>
/// <remarks>
/// Jellyfin 13 removed <c>IServerEntryPoint</c>; <see cref="IPluginServiceRegistrator"/> plus an
/// <see cref="IHostedService"/> is the supported replacement. This type must keep a parameterless
/// constructor because Jellyfin instantiates it with <see cref="System.Activator.CreateInstance(Type)"/>.
/// </remarks>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<IHostedService, StrmFixService>();
    }
}
