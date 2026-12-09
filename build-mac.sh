#!/usr/bin/env bash
# Builds PackPilot for Mac: dist/PackPilot.app (Apple Silicon by default), zipped on macOS, tar.gz elsewhere.
# Runs on macOS or Linux. Usage: ./build-mac.sh [osx-arm64|osx-x64]
# VERSION=x.y.z overrides the csproj version; SKIP_TESTS=1 skips the self-checks.
# On macOS the app is ad-hoc signed here. From Linux it is not, and Apple Silicon refuses unsigned code:
# on the Mac, run   codesign --force --deep --sign - PackPilot.app   once after unzipping.
set -euo pipefail
cd "$(dirname "$0")"
rid="${1:-osx-arm64}"
version="${VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/PackPilot.Mac/PackPilot.Mac.csproj)}"
app="dist/PackPilot.app"
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

[[ "${SKIP_TESTS:-}" == 1 ]] || dotnet run --project tests/PackPilot.Tests
dotnet publish src/PackPilot.Mac -c Release -r "$rid" --self-contained true -p:DebugType=none -p:Version="$version" -o "$out"

rm -rf "$app"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp -R "$out"/. "$app/Contents/MacOS/"
chmod +x "$app/Contents/MacOS/PackPilot" "$app/Contents/MacOS/Bash/"*.sh
sed "s/@VERSION@/$version/g" src/PackPilot.Mac/Info.plist > "$app/Contents/Info.plist"
cp src/PackPilot.Mac/Assets/PackPilot.icns "$app/Contents/Resources/"

if [[ "$(uname -s)" == Darwin ]]; then
    xattr -cr "$app"
    codesign --force --deep --sign - "$app"
    ditto -c -k --keepParent "$app" "dist/PackPilot-mac-$version-${rid#osx-}.zip"
else
    tar -C dist -czf "dist/PackPilot-mac-$version-${rid#osx-}.tar.gz" PackPilot.app
    echo "Not signed (built on $(uname -s)). On the Mac: codesign --force --deep --sign - PackPilot.app"
fi
echo "Built $app ($version, $rid)"
