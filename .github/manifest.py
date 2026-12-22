#!/usr/bin/env python3
"""Add a release to manifest.json. usage: manifest.py <version> <zip> <url> <changelog>"""
import datetime
import hashlib
import json
import sys

version, zip_path, url, changelog = sys.argv[1:5]

with open("manifest.json") as f:
    manifest = json.load(f)

entry = {
    "version": version,
    "changelog": changelog,
    "targetAbi": "12.4.0.0",
    "sourceUrl": url,
    "checksum": hashlib.md5(open(zip_path, "rb").read()).hexdigest(),
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
}
versions = manifest[0]["versions"]
versions[:] = [entry] + [v for v in versions if v["version"] != version]

with open("manifest.json", "w") as f:
    json.dump(manifest, f, indent=2)
    f.write("\n")
