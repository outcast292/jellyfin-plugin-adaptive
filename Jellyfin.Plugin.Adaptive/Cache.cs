using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adaptive;

public class Cache
{
    private readonly IApplicationPaths _paths;
    private readonly ILogger<Cache> _logger;

    public Cache(IApplicationPaths paths, ILogger<Cache> logger)
    {
        _paths = paths;
        _logger = logger;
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

    public Ladder? Ladder(Guid itemId) => Adaptive.Ladder.Load(LadderFile(itemId));

    public void Save(Guid itemId, Ladder ladder)
    {
        ladder.Save(LadderFile(itemId));
    }

    public void Touch(Guid itemId)
    {
        var file = LadderFile(itemId);
        if (File.Exists(file))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        }
    }

    // Drops the least recently played titles until the cache fits.
    public void Shrink(Func<Guid, bool> keep)
    {
        var limit = (Plugin.Instance?.Configuration.CacheSizeGb ?? 50) * 1024L * 1024 * 1024;
        if (!Directory.Exists(Root))
        {
            return;
        }

        var items = new DirectoryInfo(Root).GetDirectories()
            .Select(d => (Dir: d, Size: d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length), Used: File.GetLastWriteTimeUtc(Path.Combine(d.FullName, "ladder.json"))))
            .OrderBy(i => i.Used)
            .ToList();

        var total = items.Sum(i => i.Size);
        foreach (var (dir, size, _) in items)
        {
            if (total <= limit)
            {
                break;
            }

            if (Guid.TryParse(dir.Name, out var id) && keep(id))
            {
                continue;
            }

            _logger.LogInformation("Cache over {Limit} GB, removing {Dir}", limit >> 30, dir.Name);
            dir.Delete(true);
            total -= size;
        }
    }

    private string LadderFile(Guid itemId) => Path.Combine(ItemDir(itemId), "ladder.json");
}
