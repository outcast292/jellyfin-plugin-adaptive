#!/usr/bin/env python3
"""Play items through throttled links and check the player adapts cleanly.

usage: test/abr.py <api-key> <item>[@schedule][/seconds] ...

schedule is "seconds:kbps,..." where kbps 0 means unlimited, default "0:0,45:800,105:0".
Runs are played at the same time, each through its own proxy. Don't give the same item
twice: the runs would share encode jobs. ABR_LOG=<dir> keeps each run's raw log.
Needs: docker compose --profile test up -d toxiproxy
"""
import json
import os
import re
import subprocess
import sys
import threading
import time
import urllib.request
from concurrent.futures import ThreadPoolExecutor

TOXI = "http://localhost:8474"
FRAME_GAP = 1.5  # in frame durations
MAX_SKIP = 3  # frames; copy segments of open-GOP sources can lose a couple at a switch
MAX_SWAP_SKIP = 24  # frames; HEVC original next to H.264 rungs makes the player swap decoders
MAX_STALL = 25  # seconds; on a sudden 10x drop the in-flight top-rung segment has to finish first


def toxi(method, path, body=None):
    req = urllib.request.Request(TOXI + path, method=method, data=json.dumps(body).encode() if body else None)
    try:
        return urllib.request.urlopen(req).read()
    except urllib.error.HTTPError as e:
        if e.code not in (404, 409):
            raise


def set_rate(proxy, kbps):
    toxi("DELETE", f"/proxies/{proxy}/toxics/bw")
    if kbps:
        toxi("POST", f"/proxies/{proxy}/toxics", {"name": "bw", "type": "bandwidth", "stream": "downstream",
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
        raise RuntimeError(f"not adaptive: direct={source['SupportsDirectPlay']} url={source.get('TranscodingUrl')}")
    return source["TranscodingUrl"]


def ladder(path):
    lines = urllib.request.urlopen("http://localhost:8096" + path).read().decode().splitlines()
    rungs = {int(re.search(r"BANDWIDTH=(\d+)", l)[1]): lines[i + 1].split("/")[0]
             for i, l in enumerate(lines) if l.startswith("#EXT-X-STREAM-INF")}
    mixed = len({re.search(r'CODECS="(\w+)', l)[1] for l in lines if l.startswith("#EXT-X-STREAM-INF")}) > 1
    return rungs, mixed


def play(n, key, spec):
    item, _, rest = spec.partition("@")
    sched, _, seconds = rest.partition("/")
    schedule = [tuple(map(int, p.split(":"))) for p in (sched or "0:0,45:800,105:0").split(",")]
    out = [f"== {spec}"]
    say = out.append

    # Like jellyfin-web's bitrate test: the client reports the link speed it measured at start.
    path = playback_url(item, key, schedule[0][1] * 1000 or 120_000_000)
    rungs, mixed = ladder(path)

    proxy, port, name = f"jf-{n}", 8100 + n, f"abr-player-{os.getpid()}-{n}"
    toxi("POST", "/proxies", {"name": proxy, "listen": f"0.0.0.0:{port}", "upstream": "jellyfin:8096"})
    set_rate(proxy, 0)

    cmd = ["docker", "compose", "--profile", "test", "run", "--rm", "--name", name,
           "-e", os.environ.get("ABR_GST_DEBUG", "GST_DEBUG=hlsdemux2:4"), "player",
           "gst-launch-1.0", "-v", "playbin3", f"uri=http://toxiproxy:{port}{path}",
           "video-sink=identity silent=false ! fakesink sync=true", "audio-sink=fakesink sync=true"]
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
    start = time.monotonic()

    def drive():
        for at, kbps in schedule:
            time.sleep(max(0, start + at - time.monotonic()))
            set_rate(proxy, kbps)
            say(f"{at:6.1f}s  link {'unlimited' if not kbps else f'{kbps} kbps'}")

    threading.Thread(target=drive, daemon=True).start()
    timer = threading.Timer(float(seconds), proc.terminate) if seconds else None
    if timer:
        timer.start()

    logdir = os.environ.get("ABR_LOG")
    raw = open(os.path.join(logdir, f"{n}-{item[:8]}.log"), "w") if logdir else None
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
            say(f"{now:6.1f}s  -> {switches[-1][1]}")
        elif m := re.search(r"initial variant selected : `variant-(\d+)bps", line):
            switches.append((now, rungs.get(int(m[1]), m[1])))
            say(f"{now:6.1f}s  start {switches[-1][1]}")
        elif "ERROR" in line or "error:" in line.lower():
            errors.append(f"{now:6.1f}s  {line.strip()[:160]}")
    proc.wait()
    if timer:
        timer.cancel()
    subprocess.run(["docker", "rm", "-f", name], capture_output=True)
    toxi("DELETE", f"/proxies/{proxy}")

    stalls = [(a[0], b[0] - a[0]) for a, b in zip(frames, frames[1:]) if b[0] - a[0] > 1.0]
    jumps = [(b[0], b[1] - a[1], a[2]) for a, b in zip(frames, frames[1:])
             if not 0 < b[1] - a[1] < FRAME_GAP * a[2]]
    for at, d in stalls:
        say(f"  stall  {at:6.1f}s  {d:.1f}s")
    for at, d, fd in jumps[:20]:
        say(f"  jump   {at:6.1f}s  {d / fd:+.1f} frames")
    for e in errors[:10]:
        say(f"  error  {e}")

    # A timed run only has to play smoothly; a full one must also drop and climb back.
    dropped = any(r in ("576", "360") for _, r in switches)
    climbed = bool(switches) and switches[-1][1] in ("orig", "720")
    skip = MAX_SWAP_SKIP if mixed else MAX_SKIP
    bad_jumps = [j for j in jumps if not 0 < j[1] / j[2] <= skip + 0.5]
    ok = (bool(seconds) or (dropped and climbed)) and not bad_jumps and not errors and all(d < MAX_STALL for _, d in stalls)
    first = f"{frames[0][0]:.1f}" if frames else "-"
    row = (spec, first, len(frames), " ".join(r for _, r in switches), len(stalls),
           f"{max((d for _, d in stalls), default=0):.1f}", len(jumps), len(errors), "PASS" if ok else "FAIL")
    return "\n".join(out), row


def main():
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    key, specs = sys.argv[1], sys.argv[2:]
    with ThreadPoolExecutor(len(specs)) as pool:
        results = list(pool.map(lambda a: play(a[0], key, a[1]), enumerate(specs)))

    for text, _ in results:
        print(text, end="\n\n")
    head = ("run", "first", "frames", "rungs", "stalls", "worst", "jumps", "errors", "")
    rows = [head] + [r for _, r in results]
    widths = [max(len(str(r[i])) for r in rows) for i in range(len(head))]
    for r in rows:
        print("  ".join(str(c).ljust(w) for c, w in zip(r, widths)))
    sys.exit(0 if all(r[-1] == "PASS" for _, r in results) else 1)


if __name__ == "__main__":
    main()
