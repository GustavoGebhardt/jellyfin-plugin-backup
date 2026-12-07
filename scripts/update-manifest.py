#!/usr/bin/env python3
"""Adds a release to a Jellyfin plugin repository manifest (manifest.json).

Usage: update-manifest.py <manifest.json> <meta.json> <zip url> <md5>
The manifest is created when missing; an existing entry for the same version is replaced.
"""
import json
import os
import sys

manifest_path, meta_path, url, checksum = sys.argv[1:5]
meta = json.load(open(meta_path))
manifest = json.load(open(manifest_path)) if os.path.exists(manifest_path) else []

plugin = next((p for p in manifest if p["guid"] == meta["guid"]), None)
if plugin is None:
    plugin = {"guid": meta["guid"], "versions": []}
    manifest.append(plugin)

for key in ("name", "description", "overview", "owner", "category"):
    plugin[key] = meta[key]
plugin["imageUrl"] = plugin.get("imageUrl", "")

plugin["versions"] = [v for v in plugin["versions"] if v["version"] != meta["version"]]
plugin["versions"].insert(0, {
    "version": meta["version"],
    "changelog": meta["changelog"],
    "targetAbi": meta["targetAbi"],
    "sourceUrl": url,
    "checksum": checksum,
    "timestamp": meta["timestamp"],
})
plugin["versions"].sort(key=lambda v: tuple(int(x) for x in v["version"].split(".")), reverse=True)

with open(manifest_path, "w") as f:
    json.dump(manifest, f, indent=2)
    f.write("\n")
