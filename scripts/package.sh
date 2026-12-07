#!/usr/bin/env bash
# Builds the plugin and writes artifacts/backup-manager_<version>.zip plus its MD5 and SHA-256.
# Usage: scripts/package.sh <version, e.g. 1.0.0.0> [changelog]
set -euo pipefail

version="${1:?version, e.g. 1.0.0.0}"
changelog="${2:-}"
root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/artifacts"
stage="$out/stage"

rm -rf "$out"
mkdir -p "$stage"

dotnet publish "$root/src/Jellyfin.Plugin.BackupManager/Jellyfin.Plugin.BackupManager.csproj" \
  -c Release -o "$out/publish" \
  -p:Version="$version" -p:AssemblyVersion="$version" -p:FileVersion="$version"

# Only the plugin and its own dependencies; Jellyfin's assemblies are excluded by the project.
cp "$out/publish/"*.dll "$stage/"

python3 - "$root/build.yaml" "$version" "$changelog" "$stage/meta.json" <<'EOF'
import json, re, sys, datetime
text, version, changelog, target = open(sys.argv[1]).read(), sys.argv[2], sys.argv[3], sys.argv[4]
def field(name):
    m = re.search(r'^%s:\s*"([^"]*)"' % name, text, re.M)
    return m.group(1) if m else ""
desc = re.search(r'^description:\s*>\n((?:  .*\n?)+)', text, re.M)
json.dump({
    "category": field("category"),
    "changelog": changelog,
    "description": " ".join(desc.group(1).split()) if desc else "",
    "guid": field("guid"),
    "name": field("name"),
    "overview": field("overview"),
    "owner": field("owner"),
    "targetAbi": field("targetAbi"),
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    "version": version,
}, open(target, "w"), indent=2)
EOF

zip="$out/backup-manager_${version}.zip"
python3 - "$stage" "$zip" <<'EOF'
import os, sys, zipfile
stage, target = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as z:
    for name in sorted(os.listdir(stage)):
        z.write(os.path.join(stage, name), name)
EOF
md5sum "$zip" | cut -d' ' -f1 > "$zip.md5"
(cd "$out" && sha256sum "$(basename "$zip")" > "$(basename "$zip").sha256")
echo "$zip"
