using Jellyfin.Data.Enums;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adaptive;

public class PlaybackInfoFilter : IAsyncActionFilter
{
    private readonly INetworkManager _network;
    private readonly IAuthorizationContext _auth;
    private readonly Cache _cache;
    private readonly ILogger<PlaybackInfoFilter> _logger;

    public PlaybackInfoFilter(INetworkManager network, IAuthorizationContext auth, Cache cache, ILogger<PlaybackInfoFilter> logger)
    {
        _network = network;
        _auth = auth;
        _cache = cache;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var done = await next().ConfigureAwait(false);

        if (context.ActionDescriptor.RouteValues["action"] is not ("GetPostedPlaybackInfo" or "GetPlaybackInfo")
            || done.Result is not ObjectResult { Value: PlaybackInfoResponse response }
            || Plugin.Instance?.Configuration.Enabled != true)
        {
            return;
        }

        var http = context.HttpContext;
        if (_network.IsInLocalNetwork(http.GetNormalizedRemoteIP())
            || !Guid.TryParse(context.RouteData.Values["itemId"]?.ToString(), out var itemId)
            || !_cache.HasLadder(itemId))
        {
            return;
        }

        var token = (await _auth.GetAuthorizationInfo(http).ConfigureAwait(false)).Token;
        foreach (var source in response.MediaSources)
        {
            source.SupportsDirectPlay = false;
            source.SupportsDirectStream = false;
            source.SupportsTranscoding = true;
            source.TranscodingUrl = $"/Adaptive/{itemId:N}/master.m3u8?ApiKey={token}";
            source.TranscodingSubProtocol = MediaStreamProtocol.hls;
            source.TranscodingContainer = "ts";
        }

        _logger.LogInformation("Serving adaptive ladder for {ItemId}", itemId);
    }
}
