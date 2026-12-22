using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Adaptive.Configuration;

public class PluginConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;

    // Empty means <jellyfin cache>/adaptive.
    public string CachePath { get; set; } = string.Empty;

    public int CacheSizeGb { get; set; } = 50;
}
