using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Adaptive;

[ApiController]
[Authorize]
[Route("Adaptive/{itemId}")]
public partial class AdaptiveController : ControllerBase
{
    private readonly Cache _cache;
    private readonly Encoder _encoder;

    public AdaptiveController(Cache cache, Encoder encoder)
    {
        _cache = cache;
        _encoder = encoder;
    }

    [HttpGet("master.m3u8")]
    public IActionResult Master([FromRoute] Guid itemId, [FromQuery] string? apiKey, [FromQuery] string? start, [FromQuery] bool copyAudio = false)
    {
        var ladder = _cache.Ladder(itemId);
        if (ladder is null)
        {
            return NotFound();
        }

        _cache.Touch(itemId);
        return Playlist(ladder.MasterPlaylist(start ?? ladder.StartFor(null), copyAudio), apiKey);
    }

    [HttpGet("{rung}/index.m3u8")]
    public IActionResult Media([FromRoute] Guid itemId, [FromRoute] string rung, [FromQuery] string? apiKey)
    {
        var ladder = _cache.Ladder(itemId);
        if (ladder is null || !IsRung(ladder, rung))
        {
            return NotFound();
        }

        return Playlist(ladder.MediaPlaylist(), apiKey);
    }

    [HttpGet("{rung}/{n:int}.ts")]
    public async Task<IActionResult> Segment([FromRoute] Guid itemId, [FromRoute] string rung, [FromRoute] int n)
    {
        var ladder = _cache.Ladder(itemId);
        if (ladder is null || !IsRung(ladder, rung) || n < 0 || n >= ladder.Count)
        {
            return NotFound();
        }

        var file = await _encoder.Segment(itemId, ladder, rung, n, HttpContext.RequestAborted).ConfigureAwait(false);
        return file is null ? StatusCode(503) : PhysicalFile(file, "video/mp2t");
    }

    private static bool IsRung(Ladder ladder, string rung) =>
        rung is "aac" || (rung is "copy" && ladder.CanCopyAudio) || ladder.Rungs.Any(r => r.Name == rung);

    // Native players drop the query string when resolving relative URIs, so carry the key along.
    private ContentResult Playlist(string text, string? apiKey)
    {
        var key = apiKey is null ? string.Empty : "?ApiKey=" + apiKey;
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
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

        return Content(sb.ToString().TrimEnd('\n') + "\n", "application/vnd.apple.mpegurl");
    }

    [GeneratedRegex("URI=\"([^\"]+)\"")]
    private static partial Regex UriAttr();
}
