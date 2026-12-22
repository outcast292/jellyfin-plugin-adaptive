# Benchmarks

Baseline numbers for the current ladder, to compare against when changing encoder settings or the rig.

## How it's measured

- Quality: VMAF (`linuxserver/ffmpeg`, jellyfin-ffmpeg has no libvmaf), each rung scaled back up to 1080p like a TV would.
  Average of three generated 10 s clips: a clean title card, a detailed slow pan, heavy grain.
- Speed: whole ladder encoded in one ffmpeg, as the plugin does. Target box is a Xeon E5-1620 (4c/8t, no AVX2),
  emulated on a faster machine with `--cpuset-cpus=0-7`, AVX2 off, then scaled by single-thread score (÷2.3).
  Treat speeds as ±20%. `--cpus` limits gave unstable numbers.
- Playback: `test/abr.py` (toxiproxy + GStreamer hlsdemux2). Schedule rates are kbit/s.

## Ladder (x264 veryfast, capped CRF)

| Rung | Cap | Before | Now (kbps / VMAF) |
|---|---|---|---|
| 720p | 2.5 Mbps, CRF 21 | 2298 / 81.5 | 1908 / 81.6 |
| 576p | 0.9 Mbps, CRF 23 | 480p: 1027 / 70.3 | 708 / 72.4 |
| 360p | 0.4 Mbps, CRF 23 | 468 / 58.3 | 322 / 57.1 |

Around 0.75 Mbps, near-HD options:

| Option | VMAF | Realtime on E5 |
|---|---|---|
| 720p medium | 77.3 | no |
| 576p faster | 74.5 | tight |
| 720p veryfast | 74.2 | tight |
| 576p veryfast (used) | 72.4 | yes |
| 540p veryfast | 70.6 | yes |
| 480p veryfast | 69.8 | yes |

An encoded 1080p rung at 3.5 Mbps scores 81.6, same as 720p at 1.9 Mbps, and no ladder with it reaches realtime on the E5.

## Encode speed on the E5 (estimated)

| Ladder | H.264 source | HEVC source |
|---|---|---|
| Old x264 720/480/360 | 1.26× | 1.05–1.19× |
| Old x265 720/480/360 | – | 0.50× |
| Current | 1.26× | 1.24× |
| 1080p rung added | 0.7–0.9× | 0.65–0.89× |

## Extreme drop (unlimited → 800 kbit/s → unlimited)

| Source | 4 s segments | 2 s segments |
|---|---|---|
| Remux 20 Mbps, keyframes every 1 s | 28.9 s stall | 20.3 s |
| H.264, keyframes every 5 s | 18.3 s | 18.3 s |
| HEVC, keyframes every 3.7 s | 10.8 s | 10.4 s |

2 s segments cost about 2% more bits at the same VMAF.
