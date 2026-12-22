#!/usr/bin/env bash
# Shared by the signed App release and the isolated, ad-hoc packaging smoke.
set -euo pipefail
publish_dir="${1:?App publish directory required}"
icon="${2:?Sunder icon required}"
shift 2
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
host="$publish_dir/RuntimeHost"
host_version="$(jq -er '.libraries | keys[] | select(startswith("Sunder.Host.Supervisor/")) | split("/")[1] | split("-")[0]' \
  "$host/Sunder.Host.Supervisor.deps.json")"
[[ "$host_version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]

bundle() {
  local root="$1" executable="$2" name="$3" identifier="$4"
  local staging
  staging="$(mktemp -d "$publish_dir/.host.XXXXXX")"
  # Non-Mach-O files under MacOS acquire signatures in extended attributes.
  # A Full update carries only file bytes. Seal the managed files as resources
  # and use the SDK apphost bound to the self-contained runtime there.
  mkdir -p "$staging/Contents/MacOS"
  mv "$root/$executable.bundle" "$staging/Contents/MacOS/$executable"
  rm "$root/$executable"
  mv "$root" "$staging/Contents/Resources"
  cp "$icon" "$staging/Contents/Resources/Sunder.icns"
  cat > "$staging/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key>
  <string>$identifier</string>
  <key>NSAppBundlesUsageDescription</key>
  <string>$name lets the packages you run update or modify other apps on your Mac.</string>
  <key>CFBundleName</key>
  <string>$name</string>
  <key>CFBundleDisplayName</key>
  <string>$name</string>
  <key>CFBundleExecutable</key>
  <string>$executable</string>
  <key>CFBundleIconFile</key>
  <string>Sunder.icns</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>$host_version</string>
  <key>CFBundleVersion</key>
  <string>$host_version</string>
  <key>LSBackgroundOnly</key>
  <true/>
</dict>
</plist>
PLIST
  mkdir "$root"
  mv "$staging" "$root/$name.app"
}

bundle "$host/RuntimeHost" "Sunder.Runtime.Host" "Sunder Runtime" "dev.sunder.runtime"
bundle "$host" "Sunder.Host.Supervisor" "Sunder Supervisor" "dev.sunder.supervisor"
supervisor="$host/Sunder Supervisor.app"
resources="$supervisor/Contents/Resources"
runtime="$resources/RuntimeHost/Sunder Runtime.app"
guardian="$runtime/Contents/Resources/Sunder.Host.Guardian"
codesign "$@" "$resources"/*.dylib "$runtime/Contents/Resources"/*.dylib
codesign "$@" --entitlements "$script_dir/supervisor.entitlements.plist" "$guardian" "$runtime" "$supervisor"
codesign --verify --strict "$guardian"
codesign --verify --deep --strict "$runtime"
codesign --verify --deep --strict "$supervisor"
