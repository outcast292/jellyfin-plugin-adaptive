#!/usr/bin/env python3
"""Play an item through a throttled link and check the player adapts cleanly.

usage: test/abr.py <item-id> <api-key> [schedule]

schedule is "seconds:kbps,..." where kbps 0 means unlimited,
default "0:0,45:800,105:0". Needs: docker compose --profile test up -d toxiproxy
"""
import json
import os
import re
import subprocess
import sys
import threading
import time
import urllib.request

TOXI = "http://localhost:8474"
FRAME_GAP = 1.5  # in frame durations
MAX_SKIP = 3  # frames; copy segments of open-GOP sources can lose a couple at a switch
MAX_STALL = 25  # seconds; on a sudden 10x drop the in-flight top-rung segment has to finish first


def toxi(method, path, body=None):
    req = urllib.request.Request(TOXI + path, method=method, data=json.dumps(body).encode() if body else None)
    try:
        return urllib.request.urlopen(req).read()
    except urllib.error.HTTPError as e:
        if e.code not in (404, 409):
            raise


def set_rate(kbps):
    toxi("DELETE", "/proxies/jf/toxics/bw")
    if kbps:
        toxi("POST", "/proxies/jf/toxics", {"name": "bw", "type": "bandwidth", "stream": "downstream",
                                           "attributes": {"rate": kbps // 8}})


# Roughly what jellyfin-web sends from an LG TV.
PROFILE = {
    "DirectPlayProfiles": [{"Container": "mkv,mp4", "Type": "Video", "VideoCodec": "h264,hevc", "AudioCodec": "aac,ac3,eac3"}],
    "TranscodingProfiles": [{"Container": "ts", "Type": "Video", "Protocol": "hls", "VideoCodec": "h264,hevc", "AudioCodec": "aac,ac3,eac3"}],
}


def playback_url(item, key, max_bitrate):
    body = json.dumps({"MaxStreamingBitrate": max_bitrate, "DeviceProfile": PROFILE}).encode()
    req = urllib.request.Request(f"http://localhost:8096/Items/{item}/PlaybackInfo", data=body, method="POST",
                                 headers={"Content-Type": "application/json", "Authorization": f'MediaBrowser Token="{key}"'})
    source = json.load(urllib.request.urlopen(req))["MediaSources"][0]
    if not source.get("TranscodingUrl", "").startswith("/Adaptive/"):
        sys.exit(f"not adaptive: direct={source['SupportsDirectPlay']} url={source.get('TranscodingUrl')}")
    return source["TranscodingUrl"]


def ladder(path):
    lines = urllib.request.urlopen("http://localhost:8096" + path).read().decode().splitlines()
    return {int(re.search(r"BANDWIDTH=(\d+)", l)[1]): lines[i + 1].split("/")[0]
            for i, l in enumerate(lines) if l.startswith("#EXT-X-STREAM-INF")}


def main():
    item, key = sys.argv[1], sys.argv[2]
    schedule = [tuple(map(int, p.split(":"))) for p in (sys.argv[3] if len(sys.argv) > 3 else "0:0,45:800,105:0").split(",")]
    # Like jellyfin-web's bitrate test: the client reports the link speed it measured at start.
    path = playback_url(item, key, schedule[0][1] * 1000 or 120_000_000)
    rungs = ladder(path)
    print("playing", path.split("?")[0])

    toxi("POST", "/proxies", {"name": "jf", "listen": "0.0.0.0:8097", "upstream": "jellyfin:8096"})
    set_rate(0)

    cmd = ["docker", "compose", "--profile", "test", "run", "--rm", "--name", "abr-player", "-e", os.environ.get("ABR_GST_DEBUG", "GST_DEBUG=hlsdemux2:4"), "player",
           "gst-launch-1.0", "-v", "playbin3", f"uri=http://toxiproxy:8097{path}",
           "video-sink=identity silent=false ! fakesink sync=true", "audio-sink=fakesink sync=true"]
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
    start = time.monotonic()

    def drive():
        for at, kbps in schedule:
            time.sleep(max(0, start + at - time.monotonic()))
            set_rate(kbps)
            print(f"{at:6.1f}s  link {'unlimited' if not kbps else f'{kbps} kbps'}")

    threading.Thread(target=drive, daemon=True).start()
    if os.environ.get("ABR_SECONDS"):
        threading.Timer(float(os.environ["ABR_SECONDS"]), proc.terminate).start()

    raw = open(os.environ["ABR_LOG"], "w") if os.environ.get("ABR_LOG") else None
    frames, switches, errors = [], [], []
    for line in proc.stdout:
        now = time.monotonic() - start
        if raw:
            raw.write(f"{now:7.2f} {line}")
        if m := re.search(r"pts: (\d+):(\d+):([\d.]+), duration: (\d+):(\d+):([\d.]+)", line):
            h, mi, s, dh, dm, ds = m.groups()
            frames.append((now, int(h) * 3600 + int(mi) * 60 + float(s), int(dh) * 3600 + int(dm) * 60 + float(ds)))
        elif m := re.search(r"switching to bitrate (\d+)bps", line):
            switches.append((now, rungs.get(int(m[1]), m[1])))
            print(f"{now:6.1f}s  -> {switches[-1][1]}")
        elif m := re.search(r"initial variant selected : `variant-(\d+)bps", line):
            switches.append((now, rungs.get(int(m[1]), m[1])))
            print(f"{now:6.1f}s  start {switches[-1][1]}")
        elif "ERROR" in line or "error:" in line.lower():
            errors.append(f"{now:6.1f}s  {line.strip()[:160]}")
    proc.wait()
    subprocess.run(["docker", "rm", "-f", "abr-player"], capture_output=True)
    set_rate(0)

    stalls = [(a[0], b[0] - a[0]) for a, b in zip(frames, frames[1:]) if b[0] - a[0] > 1.0]
    jumps = [(b[0], b[1] - a[1], a[2]) for a, b in zip(frames, frames[1:])
             if not 0 < b[1] - a[1] < FRAME_GAP * a[2]]

    first = frames[0][0] if frames else float("nan")
    print(f"\nfirst frame {first:.1f}s  frames {len(frames)}  switches {len(switches)}  stalls {len(stalls)}  pts jumps {len(jumps)}  errors {len(errors)}")
    for at, d in stalls:
        print(f"  stall  {at:6.1f}s  {d:.1f}s")
    for at, d, fd in jumps[:20]:
        print(f"  jump   {at:6.1f}s  {d / fd:+.1f} frames")
    for e in errors[:10]:
        print(f"  error  {e}")

    low = [r for t, r in switches if r in ("480", "360")]
    climbed = switches and switches[-1][1] in ("orig", "720")
    bad_jumps = [j for j in jumps if not 0 < j[1] / j[2] <= MAX_SKIP + 0.5]
    ok = low and climbed and not bad_jumps and not errors and all(d < MAX_STALL for _, d in stalls)
    print("PASS" if ok else "FAIL")
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
