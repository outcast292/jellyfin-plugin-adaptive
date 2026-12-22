using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.Adaptive;

public class Cache
{
    private readonly IApplicationPaths _paths;

    public Cache(IApplicationPaths paths)
    {
        _paths = paths;
    }

    public string Root
    {
        get
        {
            var custom = Plugin.Instance?.Configuration.CachePath;
            return string.IsNullOrWhiteSpace(custom) ? Path.Combine(_paths.CachePath, "adaptive") : custom;
        }
    }

    public string ItemDir(Guid itemId) => Path.Combine(Root, itemId.ToString("N"));

    public bool HasLadder(Guid itemId) => File.Exists(Path.Combine(ItemDir(itemId), "master.m3u8"));
}
