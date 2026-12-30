using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTimingFix.Services;

/// <summary>Deletes the versions from when this plugin was called Subtitle Timing Fix.</summary>
/// <remarks>Jellyfin only clears out old versions with the same name, and otherwise loads the old one again after a later restart.</remarks>
public sealed class OldNameRemover(IPluginManager plugins, ILogger<OldNameRemover> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The main catalog can still offer this version under the old name. Jellyfin corrects that when it loads it, but never
        // delete the folder this runs from, or a version that isn't older.
        if (Plugin.Instance is not { } me)
        {
            return Task.CompletedTask;
        }

        var here = Path.GetDirectoryName(me.AssemblyFilePath);
        foreach (var old in plugins.Plugins.Where(p => p.Id == me.Id && p.Name == "Subtitle Timing Fix" && !string.IsNullOrEmpty(p.Path) && p.Version < me.Version
            && !string.Equals(Path.TrimEndingDirectorySeparator(p.Path), here, StringComparison.Ordinal)).ToList())
        {
            try
            {
                // Removing an active version makes Jellyfin turn off the other one, which is this one. So then only its files go.
                if (old.Manifest.Status == PluginStatus.Active)
                {
                    Directory.Delete(old.Path, true);
                }
                else
                {
                    plugins.RemovePlugin(old);
                }

                logger.LogInformation("Removed {Name} {Version}, the old name of this plugin", old.Name, old.Version);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Couldn't remove {Name} {Version}. It's tried again at the next start", old.Name, old.Version);
            }
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
