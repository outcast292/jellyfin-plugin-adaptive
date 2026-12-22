using Xunit;

namespace Jellyfin.Plugin.Adaptive.Tests;

public class LadderTests
{
    private static Ladder Make(int height = 1080) => new()
    {
        Codec = "h264",
        Width = height * 16 / 9,
        Height = height,
        Bitrate = 8_000_000,
        Duration = 20,
        Starts = Ladder.Cut([0, 1.5, 3, 4.5, 6, 7.5, 9, 13, 19.8], 20),
    };

    [Fact]
    public void CutsAtFirstKeyframePastEachTarget()
    {
        Assert.Equal([0, 3, 4.5, 6, 9, 13], Make().Starts);
    }

    [Fact]
    public void DoesNotLeaveATinyLastSegment()
    {
        Assert.DoesNotContain(19.8, Make().Starts);
        Assert.Equal(7, Make().Length(5), 3);
    }

    [Fact]
    public void OnlyRungsBelowTheSource()
    {
        Assert.Equal(["orig", "576", "360"], Make(720).Rungs.Select(r => r.Name));
    }

    [Theory]
    [InlineData(null, "720")]
    [InlineData(120_000_000, "orig")]
    [InlineData(3_200_000, "720")]
    [InlineData(1_500_000, "576")]
    [InlineData(1_000_000, "360")]
    [InlineData(100_000, "360")]
    public void StartsOnWhatTheClientMeasured(int? max, string expected)
    {
        Assert.Equal(expected, Make().StartFor(max));
    }

    [Fact]
    public void MediaPlaylistMatchesSegments()
    {
        var text = Make().MediaPlaylist();
        Assert.Contains("#EXT-X-TARGETDURATION:7", text, StringComparison.Ordinal);
        Assert.Contains("#EXTINF:3.000,\n0.ts", text, StringComparison.Ordinal);
        Assert.EndsWith("5.ts\n#EXT-X-ENDLIST\n", text, StringComparison.Ordinal);
    }
}
