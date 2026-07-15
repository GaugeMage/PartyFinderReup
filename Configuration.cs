using System;
using Dalamud.Configuration;

namespace PartyFinderReup;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>
    /// Master switch. When enabled, the plugin will renew your Party Finder
    /// listing on the configured interval while you are recruiting.
    /// </summary>
    public bool AutoReupEnabled { get; set; } = false;

    /// <summary>
    /// How many minutes after recruitment starts before the listing is renewed.
    /// Party Finder listings expire after 60 minutes, so a value slightly below
    /// that (e.g. 55) keeps the listing continuously alive with no visible gap.
    /// </summary>
    public int ReupIntervalMinutes { get; set; } = 55;

    /// <summary>
    /// Print a short chat message each time the listing is renewed.
    /// </summary>
    public bool ShowChatNotifications { get; set; } = true;

    /// <summary>
    /// If the game clears your recruitment comment on renewal, re-apply the
    /// comment that was set when recruitment started.
    /// </summary>
    public bool PreserveComment { get; set; } = true;

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
