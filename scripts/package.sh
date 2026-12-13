#!/usr/bin/env bash
# Builds the plugin and lays out the folder to drop into Jellyfin's plugins directory.
# Needs the .NET 10 SDK and internet access for NuGet (Jellyfin.Controller / Model / Common 12.0.0).
set -euo pipefail
cd "$(dirname "$0")/.."
VERSION=$(grep -E '^version:' build.yaml | sed -E 's/version: *"([^"]+)"/\1/')
OUT="dist/Hoshi_${VERSION}"
rm -rf dist && mkdir -p "$OUT"
dotnet publish src/Jellyfin.Plugin.Hoshi -c Release -o "$OUT"
# Only the plugin and its engine belong in the folder; the server provides everything else.
find "$OUT" -type f ! -name 'Jellyfin.Plugin.Hoshi.dll' ! -name 'Hoshi.Core.dll' -delete
( cd dist && zip -qr "Hoshi_${VERSION}.zip" "Hoshi_${VERSION}" )
echo
echo "Built: dist/Hoshi_${VERSION}/  and  dist/Hoshi_${VERSION}.zip"
ls -l "$OUT"
