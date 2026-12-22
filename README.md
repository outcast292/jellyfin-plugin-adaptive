# jellyfin-plugin-adaptive

Adaptive bitrate streaming for Jellyfin remote playback.

Jellyfin picks a bitrate once when playback starts and keeps it. When the connection drops mid-movie you get buffering; when it comes back, quality never goes up again.

This plugin gives remote clients a real HLS bitrate ladder, so the player on the TV switches quality on its own, down and back up:

- **orig** – the source video, stream-copied (same picture as direct play)
- **720p (≤2.5 Mbps) / 576p (≤0.9 Mbps) / 360p (≤0.4 Mbps)** – H.264, capped CRF: simple scenes take far fewer bits, busy ones are held to the cap

Playback on your local network is not touched and keeps direct playing.

> Targets Jellyfin 12.4. Early days – feedback welcome.

## How it works

1. A remote client asks for playback info. If the title qualifies, the plugin swaps the answer for its own HLS master playlist. Otherwise Jellyfin behaves as usual.
2. Segments are cut at the source's keyframes (from Jellyfin's keyframe data or the Matroska cues), and every rung is cut at exactly the same points.
3. The first time a title is played remotely, ffmpeg encodes the lower rungs just ahead of the player and keeps them in the cache. Later plays cost nothing. The original rung is stream-copied on the fly and not kept.
4. The client's own speed test picks the starting rung; after that the player adapts by itself.

A title qualifies when the client is remote, the video is H.264 or HEVC, the client can play that codec over HLS, the default audio track is used, and subtitles are off or delivered as text. Non-Matroska files without stored keyframes are scanned in the background and play the usual way until that's done.

Encoding cost on CPU, 1080p source, all three rungs at once: about 6× realtime on a Ryzen 7 8845HS (16 threads), about 1.2× on a 4-core Sandy Bridge Xeon (E5-1620). HEVC rungs were dropped because x265 runs at about 0.5× realtime on that class of CPU.

## Settings

Dashboard → Plugins → Adaptive Streaming:

- **Cache path** – where encoded rungs go (default: Jellyfin's cache folder)
- **Cache size** – least recently played titles are removed above this

## Known limits

- A sudden, very large drop (say 100 Mbps to 1 Mbps) while on the top rung can still stall for 10–20 s: the segment being downloaded has to finish before the player can switch. After that it adapts normally.
- With HEVC sources the player swaps decoders when it moves between the original and an encoded rung; that can skip up to a second of video.
- HDR sources: the lower rungs are 8-bit SDR without tone mapping.
- Only the default audio track; image subtitles (PGS, VobSub) fall back to normal Jellyfin playback.

## Install

1. Dashboard → Plugins → Repositories (the gear/manage icon) → add:
   ```
   https://raw.githubusercontent.com/outcast292/jellyfin-plugin-adaptive/main/manifest.json
   ```
2. Catalog → **Adaptive Streaming** → Install.
3. Restart Jellyfin.

Manual install: grab `jellyfin-plugin-adaptive.zip` from the releases, unzip it into `<jellyfin config>/plugins/Adaptive/` and restart.

## Development

Open the folder in VS Code and reopen in the dev container, or use any machine with the .NET 10 SDK.

```sh
dotnet publish Jellyfin.Plugin.Adaptive -c Release -o dist/Adaptive
docker compose up -d
```

Jellyfin runs on http://localhost:8096 with the plugin loaded. Put test videos in `dev/media`. To make your browser count as remote, set Dashboard → Networking → LAN networks to something unused like `192.0.2.0/24`.

`dotnet test` runs the unit tests. `test/abr.py` plays a title through a throttled link with a headless GStreamer player and checks that it switches down and back up without frame skips:

```sh
docker compose --profile test up -d toxiproxy
python3 test/abr.py <api-key> <item-id>                  # unlimited, 800 kbps at 45s, unlimited at 105s
python3 test/abr.py <api-key> <item-a>@0:1500/90 <item-b>@0:0,30:1000,60:0
```

Each `item@seconds:kbps,...[/stop-after]` runs at the same time as the others, through its own proxy; use a different item for each.

## License

GPL-3.0
