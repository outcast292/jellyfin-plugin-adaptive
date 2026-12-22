# jellyfin-plugin-adaptive

Adaptive bitrate streaming for Jellyfin remote playback.

Jellyfin picks a bitrate once when playback starts and keeps it. When the connection drops mid-movie you get buffering; when it comes back, quality never goes up again.

This plugin gives remote clients a real HLS bitrate ladder, so the player on the TV switches quality on its own, down and back up:

- **original** – the source video, stream-copied (same quality as direct play)
- **720p / 480p / 360p** – H.264, encoded the first time a title is played remotely and kept in a cache

Playback on your local network is not touched and keeps direct playing.

> Work in progress. Targets Jellyfin 12.4.

## Development

Open the folder in VS Code and reopen in the dev container, or use any machine with the .NET 10 SDK.

```sh
dotnet publish Jellyfin.Plugin.Adaptive -c Release -o dist/Adaptive
docker compose up -d
```

Jellyfin runs on http://localhost:8096 with the plugin loaded. Put test videos in `dev/media`.

## License

GPL-3.0
