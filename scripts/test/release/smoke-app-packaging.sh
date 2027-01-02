#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)"
cd "$root"
work="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/sunder-package-smoke.XXXXXX")"
trap 'rm -rf "$work"' EXIT
case "$(uname -s)" in
  Linux)
    version="$(dotnet msbuild languages/csharp/dotnet/host/Sunder.App/Sunder.App.csproj -getProperty:Version)"
    bash scripts/release/package-sunder.sh --version "$version" --runtime "$1" --output-root "$work" --strict-release
    git diff --exit-code -- ':(glob)languages/csharp/dotnet/**/packages.lock.json'
    test -f "$work/velopack/stable/$1/Sunder-app-$1-stable.AppImage"
    test -f "$work/velopack/stable/$1/Sunder-$version-app-$1-stable-full.nupkg"
    pwsh -NoProfile -File scripts/test/release/smoke-desktop.ps1 \
      -Assembly "$work/publish/sunder/$1/RuntimeHost/Sunder.Host.Supervisor.dll"
    host_version="$(dotnet msbuild languages/csharp/dotnet/host/Sunder.Host.Supervisor/Sunder.Host.Supervisor.csproj -getProperty:Version)"
    python3 -B scripts/test/release/smoke-host.py "$work/publish/sunder/$1/RuntimeHost" --expected-version "$host_version"
    cli_version="$(dotnet msbuild languages/csharp/dotnet/host/Sunder.Cli/Sunder.Cli.csproj -getProperty:Version)"
    "$work/publish/sunder/$1/Cli/sunder" version --json | jq -e --arg version "$cli_version" '.success and .data.version == $version'
    ;;
  Darwin)
    swiftc -typecheck scripts/release/macos/render-sunder-dmg-background.swift
    # Exercise the real nested launchers and resource seals without release credentials.
    project=languages/csharp/dotnet/host/Sunder.Host.Supervisor/Sunder.Host.Supervisor.csproj
    host_version="$(dotnet msbuild "$project" -getProperty:Version)"
    dotnet publish "$project" -c Release -r "$1" --self-contained true \
      -p:RestoreLockedMode=false -p:NuGetLockFilePath="obj/packages.$1.lock.json" \
      -p:IncludeSourceRevisionInInformationalVersion=false -p:SunderPackageDesktopApp=true \
      -p:SunderDesktopShellRoot="$root/artifacts/desktop" \
      -o "$work/publish/RuntimeHost"
    pwsh -NoProfile -File scripts/release/app-desktop.ps1 -Root "$root/artifacts/desktop" \
      -Assembly "$work/publish/RuntimeHost/Sunder.Host.Supervisor.dll"
    python3 -B scripts/release/native_release.py check-bundled-host --directory "$work/publish" --rid "$1"
    icon="$(bash scripts/release/macos/create-icon.sh "$work/icons")"
    bash scripts/release/macos/bundle-host.sh "$work/publish" "$icon" \
      --force --options runtime --timestamp=none --sign -
    supervisor="$work/publish/RuntimeHost/Sunder Supervisor.app"
    python3 -B scripts/release/macos/verify_architecture.py "$supervisor" "$1"
    runtime="$supervisor/Contents/Resources/RuntimeHost/Sunder Runtime.app"
    cmp "$icon" "$supervisor/Contents/Resources/Sunder.icns"
    cmp "$icon" "$runtime/Contents/Resources/Sunder.icns"
    python3 -B scripts/test/release/smoke-host.py "$supervisor/Contents/MacOS" --expected-version "$host_version"
    app="$work/Sunder.app"
    mkdir -p "$app/Contents/MacOS"
    python3 - "$app" <<'PY'
import pathlib, plistlib, sys
root = pathlib.Path(sys.argv[1]) / 'Contents'
(root / 'Info.plist').write_bytes(plistlib.dumps(dict(CFBundleExecutable='Sunder', CFBundleIdentifier='com.younics.sunder.fixture', CFBundleName='Sunder', CFBundlePackageType='APPL')))
(root / 'MacOS/Sunder').write_text('#!/usr/bin/env bash\nexit 0\n')
(root / 'MacOS/Sunder').chmod(0o755)
PY
    bash scripts/release/macos/create-sunder-dmg.sh --app "$app" --output "$work/Sunder.dmg"
    bash scripts/release/macos/verify-sunder-dmg.sh "$work/Sunder.dmg"
    ;;
  *) echo 'Unsupported packaging-smoke platform' >&2; exit 1 ;;
esac
