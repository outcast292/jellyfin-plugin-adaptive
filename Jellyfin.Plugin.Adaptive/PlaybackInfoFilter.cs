using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.MediaEncoding.Keyframes.FfProbe;
using Jellyfin.MediaEncoding.Keyframes.Matroska;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adaptive;

public class PlaybackInfoFilter : IAsyncActionFilter
{
    // Reasons Jellyfin gives for transcoding that a stream copy of the video still satisfies.
    private const TranscodeReason CopyOk = TranscodeReason.ContainerNotSupported | TranscodeReason.ContainerBitrateExceedsLimit
        | TranscodeReason.VideoBitrateNotSupported | TranscodeReason.AudioCodecNotSupported | TranscodeReason.AudioChannelsNotSupported
        | TranscodeReason.AudioProfileNotSupported | TranscodeReason.AudioSampleRateNotSupported | TranscodeReason.AudioBitDepthNotSupported
        | TranscodeReason.AudioBitrateNotSupported | TranscodeReason.SecondaryAudioNotSupported;

    private static readonly ConcurrentDictionary<Guid, byte> Probing = new();

    private readonly INetworkManager _network;
    private readonly IAuthorizationContext _auth;
    private readonly IKeyframeManager _keyframes;
    private readonly IMediaEncoder _media;
    private readonly Cache _cache;
    private readonly Encoder _encoder;
    private readonly ILogger<PlaybackInfoFilter> _logger;

    public PlaybackInfoFilter(INetworkManager network, IAuthorizationContext auth, IKeyframeManager keyframes, IMediaEncoder media, Cache cache, Encoder encoder, ILogger<PlaybackInfoFilter> logger)
    {
        _network = network;
        _auth = auth;
        _keyframes = keyframes;
        _media = media;
        _cache = cache;
        _encoder = encoder;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var done = await next().ConfigureAwait(false);

        if (context.ActionDescriptor.RouteValues["action"] != "GetPostedPlaybackInfo"
            || done.Result is not ObjectResult { Value: PlaybackInfoResponse response }
            || Plugin.Instance?.Configuration.Enabled != true
            || _network.IsInLocalNetwork(context.HttpContext.GetNormalizedRemoteIP()))
        {
            return;
        }

        var request = new Request(context.ActionArguments);
        string? token = null;
        var served = new List<Guid>();
        foreach (var source in response.MediaSources)
        {
            var ladder = Prepare(source, request);
            if (ladder is null || !Guid.TryParse(source.Id, out var id))
            {
                continue;
            }

            served.Add(id);
            token ??= (await _auth.GetAuthorizationInfo(context.HttpContext).ConfigureAwait(false)).Token;
            var start = ladder.StartFor(request.MaxBitrate);
            // A 640k surround track would eat most of a slow link, so those sessions get stereo AAC.
            var copyAudio = start == "orig" && ladder.CanCopyAudio && Supports(request.Profile, ladder.AudioCodec, audio: true);

            source.SupportsDirectPlay = false;
            source.SupportsDirectStream = false;
            source.SupportsTranscoding = true;
            source.TranscodingUrl = $"/Adaptive/{id:N}/master.m3u8?ApiKey={token}&start={start}&copyAudio={copyAudio}";
            source.TranscodingSubProtocol = MediaStreamProtocol.hls;
            source.TranscodingContainer = "ts";
            _logger.LogInformation("Adaptive stream for {Source}, start on {Start}", source.Name ?? source.Id, start);
        }

        _ = Task.Run(() => _cache.Shrink(id => served.Contains(id) || _encoder.IsBusy(id)));
    }

    private static bool Supports(DeviceProfile? profile, string codec, bool audio) =>
        profile?.TranscodingProfiles.Any(p => p.Protocol == MediaStreamProtocol.hls && p.Type == DlnaProfileType.Video
            && (audio ? p.AudioCodec : p.VideoCodec).Split(',').Contains(codec, StringComparer.OrdinalIgnoreCase)) == true;

    private Ladder? Prepare(MediaSourceInfo source, Request request)
    {
        if (source.Protocol != MediaProtocol.File || source.IsRemote || source.LiveStreamId is not null
            || !Guid.TryParse(source.Id, out var id)
            || (request.MediaSourceId is not null && request.MediaSourceId != source.Id))
        {
            return null;
        }

        var video = source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        var audio = source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Audio && s.Index == (source.DefaultAudioStreamIndex ?? s.Index));
        if (video?.Codec is not ("h264" or "hevc") || video.Height is not > 360 || video.Width is null
            || audio is null || audio.IsExternal || (request.AudioIndex ?? audio.Index) != audio.Index
            || !Supports(request.Profile, video.Codec, audio: false))
        {
            return null;
        }

        var direct = source.SupportsDirectPlay || source.SupportsDirectStream;
        if (!direct && (source.TranscodeReasons & ~CopyOk) != 0)
        {
            return null;
        }

        if (request.SubtitleIndex is >= 0)
        {
            var sub = source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Subtitle && s.Index == request.SubtitleIndex);
            if (sub?.DeliveryMethod != SubtitleDeliveryMethod.External)
            {
                return null;
            }
        }

        var size = new FileInfo(source.Path).Length;
        var existing = _cache.Ladder(id);
        if (existing is not null && existing.Path == source.Path && existing.Size == size && existing.Version == Ladder.CurrentVersion)
        {
            return existing;
        }

        var duration = TimeSpan.FromTicks(source.RunTimeTicks ?? 0).TotalSeconds;
        var keyframes = Keyframes(id, source.Path, duration);
        if (keyframes is null)
        {
            return null;
        }

        if (existing is not null)
        {
            Directory.Delete(_cache.ItemDir(id), true);
        }

        var ladder = new Ladder
        {
            Version = Ladder.CurrentVersion,
            Path = source.Path,
            Size = size,
            Codec = video.Codec,
            Width = video.Width.Value,
            Height = video.Height.Value,
            // Stream metadata is often missing or stale; the file itself doesn't lie.
            Bitrate = (int)Math.Max(size * 8 / Math.Max(duration, 1) - (audio.BitRate ?? 0), 500_000),
            AudioBitrate = audio.BitRate ?? 640_000,
            Profile = video.Profile ?? string.Empty,
            Level = (int)(video.Level ?? 0),
            AudioIndex = audio.Index,
            AudioCodec = audio.Codec ?? string.Empty,
            Duration = duration,
            Starts = Ladder.Cut(keyframes, duration),
        };
        _cache.Save(id, ladder);
        _logger.LogInformation("New ladder for {Path}: {Count} segments", source.Path, ladder.Count);
        return ladder;
    }

    // Keyframes from Jellyfin's database, else Matroska cues (cheap). Other files get a full ffprobe
    // scan in the background and play the usual way until it is done.
    private List<double>? Keyframes(Guid id, string path, double duration)
    {
        var data = _keyframes.GetKeyframeData(id).FirstOrDefault();
        if (data is null && path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                data = MatroskaKeyframeExtractor.GetKeyframeData(path);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or FormatException)
            {
                _logger.LogDebug(e, "No usable cues in {Path}", path);
            }
        }

        var seconds = data?.KeyframeTicks.Select(t => TimeSpan.FromTicks(t).TotalSeconds).ToList();
        if (seconds is { Count: > 1 } && duration / seconds.Count <= 12)
        {
            return seconds;
        }

        if (Probing.TryAdd(id, 0))
        {
            _logger.LogInformation("Scanning keyframes of {Path}", path);
            _ = Task.Run(async () =>
            {
                try
                {
                    await _keyframes.SaveKeyframeDataAsync(id, FfProbeKeyframeExtractor.GetKeyframeData(_media.ProbePath, path), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "Keyframe scan failed for {Path}", path);
                }
                finally
                {
                    Probing.TryRemove(id, out _);
                }
            });
        }

        return null;
    }

    private sealed class Request
    {
        public Request(IDictionary<string, object?> args)
        {
            var dto = args.TryGetValue("playbackInfoDto", out var d) ? d : null;
            T? Get<T>(string name) => args.TryGetValue(char.ToLowerInvariant(name[0]) + name[1..], out var v) && v is T t ? t
                : dto?.GetType().GetProperty(name)?.GetValue(dto) is T u ? u : default;

            Profile = Get<DeviceProfile>("DeviceProfile");
            MaxBitrate = Get<int?>("MaxStreamingBitrate");
            AudioIndex = Get<int?>("AudioStreamIndex");
            SubtitleIndex = Get<int?>("SubtitleStreamIndex");
            MediaSourceId = Get<string>("MediaSourceId");
        }

        public DeviceProfile? Profile { get; }

        public int? MaxBitrate { get; }

        public int? AudioIndex { get; }

        public int? SubtitleIndex { get; }

        public string? MediaSourceId { get; }
    }
}
