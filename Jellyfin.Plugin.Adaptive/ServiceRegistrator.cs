using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Adaptive;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<Cache>();
        services.AddSingleton<Encoder>();
        services.Configure<MvcOptions>(o => o.Filters.Add<PlaybackInfoFilter>());
    }
}
