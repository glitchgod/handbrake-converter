#!/usr/bin/env bash
# CI helper: builds the plugin zip and manifest.json. Needs VERSION and REPO (owner/name) in the environment.
set -euo pipefail
cd "$(dirname "$0")"
NAME="HandBrake Converter"
# Release notes = the first block of CHANGELOG.txt (everything up to the first empty line), as a JSON string with line breaks.
awk 'NF==0{exit} {sub(/\r$/,""); print}' CHANGELOG.txt > release-notes.txt
CHANGELOG="$(python3 -c 'import json,sys; print(json.dumps(open(sys.argv[1]).read().rstrip("\n"))[1:-1])' release-notes.txt)"
ZIP="HandBrakeConverter_${VERSION}.zip"
rm -rf out dist
dotnet publish Jellyfin.Plugin.HandBrakeConverter -c Release -o out -p:AssemblyVersion="$VERSION" -p:FileVersion="$VERSION"
mkdir -p dist
cp out/Jellyfin.Plugin.HandBrakeConverter.dll dist/
cat > dist/meta.json <<JSON
{
  "category": "General",
  "changelog": "$CHANGELOG",
  "description": "Converts your library in the background with HandBrakeCLI: automatically on a schedule or title by title, keeping the original look.",
  "guid": "6b1f3e52-8c0a-4d57-9a41-2f7d5c8e1b90",
  "name": "$NAME",
  "overview": "Converts your library in the background with HandBrakeCLI: automatically on a schedule or title by title, keeping the original look.",
  "owner": "HandBrake Converter",
  "targetAbi": "12.1.0.0",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "version": "$VERSION",
  "status": "Active",
  "autoUpdate": false,
  "assemblies": ["Jellyfin.Plugin.HandBrakeConverter.dll"]
}
JSON
(cd dist && zip -q -r "../$ZIP" .)
SUM="$(md5sum "$ZIP" | cut -d' ' -f1)"
cat > manifest.json <<JSON
[
  {
    "guid": "6b1f3e52-8c0a-4d57-9a41-2f7d5c8e1b90",
    "name": "$NAME",
    "description": "Converts your library in the background with HandBrakeCLI: automatically on a schedule or title by title, keeping the original look.",
    "overview": "Converts your library in the background with HandBrakeCLI: automatically on a schedule or title by title, keeping the original look.",
    "owner": "HandBrake Converter",
    "category": "General",
    "versions": [
      {
        "version": "$VERSION",
        "changelog": "$CHANGELOG",
        "targetAbi": "12.1.0.0",
        "sourceUrl": "https://github.com/${REPO}/releases/download/v${VERSION}/${ZIP}",
        "checksum": "$SUM",
        "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)"
      }
    ]
  }
]
JSON
echo "Built $ZIP"
