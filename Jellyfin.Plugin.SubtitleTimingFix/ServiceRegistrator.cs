using Jellyfin.Plugin.SubtitleTimingFix.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SubtitleTimingFix;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ModelStore>();
        serviceCollection.AddSingleton<GpuChoice>();
        serviceCollection.AddSingleton<AudioReader>();
        serviceCollection.AddSingleton<SubtitleStore>();
        serviceCollection.AddSingleton<FixQueue>();
        serviceCollection.AddSingleton<BulkSync>();
        serviceCollection.AddHostedService(services => services.GetRequiredService<BulkSync>());
        serviceCollection.AddSingleton<EpisodeMover>();
        serviceCollection.AddHostedService(services => services.GetRequiredService<EpisodeMover>());
        serviceCollection.AddHostedService<TaskStarter>();
        serviceCollection.AddHostedService<OldNameRemover>();
        serviceCollection.AddSingleton<WebHook>();

        // Runs in front of Jellyfin's own request pipeline, so it sees /web/index.html before the static file handler.
        serviceCollection.AddTransient<IStartupFilter, WebHookStartupFilter>();
    }
}
