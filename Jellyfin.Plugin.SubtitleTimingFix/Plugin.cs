using Jellyfin.Plugin.SubtitleTimingFix.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.SubtitleTimingFix;

/// <summary>Moves existing subtitles to the right time by listening to a small part of the audio, when someone asks for it.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginGuid = "b0a5a6c5-7d0e-4c39-9d3b-6a2f4f1b8e57";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        DataFolder = Path.Combine(applicationPaths.PluginConfigurationsPath, "SubtitleTimingFix");
    }

    public static Plugin? Instance { get; private set; }

    /// <summary>Gets the folder for the speech model, the kept originals and the lists. It survives plugin updates.</summary>
    public static string DataFolder { get; private set; } = string.Empty;

    public override string Name => "Subtitle Timing Fix";

    public override string Description => "Moves subtitles that are too early or too late to the right time by listening to the audio.";

    public override Guid Id => Guid.Parse(PluginGuid);

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "Subtitle Timing Fix",
                EmbeddedResourcePath = $"{GetType().Namespace}.Web.configPage.html",
                EnableInMainMenu = true,
                MenuIcon = "subtitles"
            }
        };
    }
}
