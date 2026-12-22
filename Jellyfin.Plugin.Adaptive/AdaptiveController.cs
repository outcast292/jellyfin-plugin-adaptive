using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Adaptive;

[ApiController]
[Authorize]
[Route("Adaptive")]
public partial class AdaptiveController : ControllerBase
{
    private readonly Cache _cache;

    public AdaptiveController(Cache cache)
    {
        _cache = cache;
    }

    [HttpGet("{itemId}/{**path}")]
    public IActionResult Get([FromRoute] Guid itemId, [FromRoute] string path, [FromQuery] string? apiKey)
    {
        var dir = Path.GetFullPath(_cache.ItemDir(itemId)) + Path.DirectorySeparatorChar;
        var file = Path.GetFullPath(Path.Combine(dir, path));
        if (!file.StartsWith(dir, StringComparison.Ordinal) || !System.IO.File.Exists(file))
        {
            return NotFound();
        }

        if (!file.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return PhysicalFile(file, "video/mp2t");
        }

        // Native players drop the query string when resolving relative URIs, so carry the key along.
        var key = apiKey is null ? string.Empty : "?ApiKey=" + apiKey;
        var sb = new StringBuilder();
        foreach (var line in System.IO.File.ReadLines(file))
        {
            if (line.Length > 0 && line[0] != '#')
            {
                sb.Append(line).Append(key);
            }
            else
            {
                sb.Append(UriAttr().Replace(line, m => $"URI=\"{m.Groups[1].Value}{key}\""));
            }

            sb.Append('\n');
        }

        return Content(sb.ToString(), "application/vnd.apple.mpegurl");
    }

    [GeneratedRegex("URI=\"([^\"]+)\"")]
    private static partial Regex UriAttr();
}
