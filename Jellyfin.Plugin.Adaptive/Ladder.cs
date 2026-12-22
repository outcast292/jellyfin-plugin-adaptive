using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.Adaptive;

public record Rung(string Name, int Height, int Bitrate, int Crf = 0);

public class Ladder
{
    // Short segments: a player that guessed too high only has to finish one of them after a drop.
    public const double SegmentLength = 2;

    // Bump when the encoded rungs change, so cached segments from older settings are thrown away.
    public const int CurrentVersion = 3;

    public int Version { get; set; }

    public string Path { get; set; } = string.Empty;

    public long Size { get; set; }

    // Source codec, "h264" or "hevc". Encoded rungs are always H.264: x265 can't keep up on older CPUs.
    public string Codec { get; set; } = string.Empty;

    public int Width { get; set; }

    public int Height { get; set; }

    public int Bitrate { get; set; }

    public string Profile { get; set; } = string.Empty;

    public int Level { get; set; }

    public int AudioIndex { get; set; }

    public int AudioBitrate { get; set; }

    public string AudioCodec { get; set; } = string.Empty;

    public double Duration { get; set; }

    public double[] Starts { get; set; } = [];

    public bool Hevc => Codec == "hevc";

    public bool CanCopyAudio => AudioCodec is "aac" or "ac3" or "eac3";

    // Capped CRF: easy scenes use fewer bits, hard ones are held to the cap. 576p beats 480p and
    // 540p at the same rate once scaled up on a 1080p screen.
    public IEnumerable<Rung> Encoded =>
        new[] { new Rung("720", 720, 2_500_000, 21), new Rung("576", 576, 900_000, 23), new Rung("360", 360, 400_000, 23) }
            .Where(r => r.Height < Height);

    public IEnumerable<Rung> Rungs => Encoded.Prepend(new Rung("orig", Height, Bitrate));

    public int Count => Starts.Length;

    public double Length(int n) => (n + 1 < Count ? Starts[n + 1] : Duration) - Starts[n];

    public static double[] Cut(IReadOnlyList<double> keyframes, double duration)
    {
        // Same rule as Jellyfin's own keyframe based HLS: cut at the first keyframe past each target.
        var starts = new List<double> { 0 };
        var target = SegmentLength;
        foreach (var k in keyframes)
        {
            if (k >= target && duration - k > 0.5)
            {
                starts.Add(k);
                target += SegmentLength;
            }
        }

        return [.. starts];
    }

    public string MasterPlaylist(string start, bool copyAudio)
    {
        var audio = copyAudio && CanCopyAudio ? "copy" : "aac";
        var audioCodec = audio == "aac" ? "mp4a.40.2" : AudioCodec switch { "ac3" => "ac-3", "eac3" => "ec-3", _ => "mp4a.40.2" };
        var audioRate = audio == "aac" ? 192_000 : AudioBitrate;

        var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n");
        sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"a\",NAME=\"Audio\",DEFAULT=YES,AUTOSELECT=YES,URI=\"{audio}/index.m3u8\"\n");

        // Players start on the first variant listed.
        foreach (var r in Rungs.OrderBy(r => r.Name != start))
        {
            var width = (int)Math.Round(Width * r.Height / (double)Height / 2) * 2;
            // Encoded rungs are capped by maxrate, the original only has its average.
            var peak = (long)(r.Name == "orig" ? r.Bitrate * 1.3 : r.Bitrate) + audioRate;
            sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-STREAM-INF:BANDWIDTH={peak},RESOLUTION={width}x{r.Height},CODECS=\"{VideoCodecTag(r)},{audioCodec}\",AUDIO=\"a\"\n");
            sb.Append(r.Name).Append("/index.m3u8\n");
        }

        return sb.ToString();
    }

    public string MediaPlaylist()
    {
        var target = Math.Ceiling(Enumerable.Range(0, Count).Max(Length));
        var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-MEDIA-SEQUENCE:0\n");
        sb.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{target}\n");
        for (var n = 0; n < Count; n++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"#EXTINF:{Length(n):0.000},\n{n}.ts\n");
        }

        return sb.Append("#EXT-X-ENDLIST\n").ToString();
    }

    public string StartFor(int? maxBitrate)
    {
        var rungs = Rungs.OrderByDescending(r => r.Bitrate).ToList();
        if (maxBitrate is not > 0)
        {
            return rungs[1].Name;
        }

        return (rungs.FirstOrDefault(r => r.Bitrate <= maxBitrate * 0.8) ?? rungs[^1]).Name;
    }

    public void Save(string file)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(this));
    }

    public static Ladder? Load(string file) =>
        File.Exists(file) ? JsonSerializer.Deserialize<Ladder>(File.ReadAllText(file)) : null;

    private string VideoCodecTag(Rung r)
    {
        if (Hevc && r.Name == "orig")
        {
            var main10 = Profile.Contains("10", StringComparison.Ordinal);
            return $"hvc1.{(main10 ? "2.4" : "1.6")}.L{(Level > 0 ? Level : 150)}.90";
        }

        if (r.Name == "orig")
        {
            var idc = Profile switch { "Baseline" or "Constrained Baseline" => "42", "Main" => "4d", _ => "64" };
            return $"avc1.{idc}00{(Level > 0 ? Level : 51):x2}";
        }

        return r.Height > 480 ? "avc1.64001f" : "avc1.64001e";
    }
}
