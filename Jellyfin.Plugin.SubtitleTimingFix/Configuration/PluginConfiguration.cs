using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SubtitleTimingFix.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Gets or sets the speech model: tiny, base or small.</summary>
    public string Model { get; set; } = "base";

    /// <summary>Gets or sets where speech is turned into text: auto (whichever is faster), gpu or cpu.</summary>
    public string Processor { get; set; } = "auto";

    /// <summary>Gets or sets how many processor threads to use. 0 means half of them, at most 4.</summary>
    public int Threads { get; set; }

    /// <summary>Gets or sets how many subtitles are worked on at the same time. 0 chooses a number that suits this server.</summary>
    public int Together { get; set; }

    /// <summary>Gets or sets how many days a fix can be undone. After that its original is deleted. 0 has no time limit.</summary>
    public int KeepDays { get; set; } = 30;

    /// <summary>Gets or sets a value indicating whether only administrators can fix subtitles.</summary>
    public bool AdminsOnly { get; set; }

    /// <summary>Gets or sets a value indicating whether new movies and episodes are checked by themselves.</summary>
    public bool CheckNew { get; set; }

    /// <summary>Gets or sets the subtitle languages that are checked when nobody picks a single subtitle. Empty means all; "und" means subtitles without a language.</summary>
    public string[] Languages { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether the option is in the item's menu even when the report window has it.</summary>
    public bool AlwaysInMenu { get; set; }

    /// <summary>Gets or sets a value indicating whether people can have subtitles made from the sound of Live TV.</summary>
    public bool ListenLiveTv { get; set; }

    /// <summary>Gets or sets a value indicating whether people can have subtitles made from the sound of movies and shows while they watch.</summary>
    public bool ListenVideos { get; set; }

    /// <summary>Gets or sets how busy, in percent, the graphics card may be when someone asks for subtitles made from the sound.</summary>
    public int ListenLimit { get; set; } = 85;
}
