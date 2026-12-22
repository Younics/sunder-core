#!/usr/bin/env bash
set -euo pipefail
repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
source_png="$repo_root/languages/csharp/dotnet/host/Sunder.App/Assets/Images/logo.png"
icon_root="${1:?Icon output directory required}"
iconset="$icon_root/Sunder.iconset"
icns="$icon_root/Sunder.icns"

if ! command -v sips >/dev/null 2>&1 || ! command -v iconutil >/dev/null 2>&1; then
  echo "macOS packaging requires sips and iconutil to create an .icns icon." >&2
  exit 1
fi
if [[ ! -f "$source_png" ]]; then
  echo "macOS packaging icon source is missing: $source_png" >&2
  exit 1
fi

rm -rf "$iconset"
rm -f "$icns"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$source_png" --out "$iconset/icon_${size}x${size}.png" >/dev/null
  sips -z "$((2 * size))" "$((2 * size))" "$source_png" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$icns"
printf '%s\n' "$icns"
