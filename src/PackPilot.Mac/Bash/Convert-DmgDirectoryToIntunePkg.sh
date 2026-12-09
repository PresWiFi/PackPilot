#!/bin/bash
# Recursively package DMGs beside their source files. Requires macOS.
# Usage: bash Convert-DmgDirectoryToIntunePkg.sh [directory]
# Defaults to the current directory. Existing PKGs are skipped.
# Standalone: the single-DMG converter is included below.
set -euo pipefail
export LC_ALL=C
umask 022

if [[ "${1:-}" != '--convert-one' ]]; then
    if [[ "${1:-}" == '--help' || "${1:-}" == '-h' ]]; then
        printf 'Usage: bash %s [directory]\nDefaults to the current directory; searches recursively.\n' "${0##*/}"
        exit 0
    fi
    [[ $# -le 1 ]] || { printf 'Specify one directory.\n' >&2; exit 1; }
    [[ "$(uname -s)" == Darwin ]] || { printf 'Run this script on a Mac.\n' >&2; exit 1; }
    directory="${1:-.}"
    [[ -d "$directory" ]] || { printf 'Directory not found: %s\n' "$directory" >&2; exit 1; }
    directory="$(cd "$directory" && pwd -P)"
    script="$(cd "$(dirname "$0")" && pwd -P)/$(basename "$0")"
    list="$(mktemp "${TMPDIR:-/tmp}/dmg-batch-list.XXXXXX")"
    trap 'rm -f "$list"' EXIT
    trap 'exit 130' INT
    trap 'exit 143' TERM

    # Snapshot first, so newly created files cannot change the traversal.
    # NUL delimiters support spaces, tabs, and newlines in file names.
    # Do not follow directory symlinks or descend into app/package bundles.
    if ! /usr/bin/find "$directory" \
        -type d \( -iname '*.app' -o -iname '*.pkg' \) -prune -o \
        -type f -iname '*.dmg' -print0 > "$list"; then
        printf 'Directory scan failed; no packages were built. Check folder permissions.\n' >&2
        exit 1
    fi
    found=0
    created=0
    skipped=0
    failed=0
    while IFS= read -r -d '' dmg; do
        found=$((found + 1))
        pkg="${dmg%.*}.pkg"
        if [[ -e "$pkg" || -L "$pkg" ]]; then
            printf '\nSKIPPED (output exists): %s\n' "$pkg"
            skipped=$((skipped + 1))
            continue
        fi
        printf '\nProcessing: %s\n' "$dmg"
        # Separate process gives each image its own error handling and cleanup.
        if /bin/bash "$script" --convert-one "$dmg" "$pkg"; then
            created=$((created + 1))
        else
            status=$?
            if [[ $status -eq 130 || $status -eq 143 ]]; then exit "$status"; fi
            failed=$((failed + 1))
            printf 'FAILED: %s (exit %s); continuing.\n' "$dmg" "$status" >&2
        fi
    done < "$list"
    printf '\nFinished. DMGs found: %s | Created: %s | Skipped: %s | Failed: %s\n' \
        "$found" "$created" "$skipped" "$failed"
    [[ $failed -eq 0 ]]
    exit $?
fi

# Internal single-image worker; no second script is required.
shift
set -euo pipefail
export LC_ALL=C
umask 022

fail() { printf 'ERROR: %s\n' "$*" >&2; exit 1; }
usage() {
    printf 'Usage: bash %s input.dmg [output.pkg] [AppName.app]\n' "${0##*/}"
}
if [[ "${1:-}" == '--help' || "${1:-}" == '-h' ]]; then usage; exit 0; fi
[[ $# -ge 1 && $# -le 3 ]] || { usage >&2; exit 1; }
[[ "$(uname -s)" == Darwin ]] || fail 'Run this script on a Mac.'
for tool in hdiutil pkgbuild pkgutil ditto xattr /usr/libexec/PlistBuddy; do
    command -v "$tool" >/dev/null 2>&1 || fail "Required tool is missing: $tool"
done

input="$1"
[[ -f "$input" ]] || fail "DMG not found: $input"
input="$(cd "$(dirname "$input")" && pwd -P)/$(basename "$input")"
output="${2:-${input%.*}.pkg}"
[[ "$output" == *.pkg ]] || fail 'Output filename must end in .pkg.'
[[ -d "$(dirname "$output")" ]] || fail 'Output folder does not exist.'
output="$(cd "$(dirname "$output")" && pwd -P)/$(basename "$output")"
[[ ! -e "$output" && ! -L "$output" ]] || fail "Output already exists: $output"
selection="${3:-}"
[[ "$selection" != */* ]] || fail 'Specify an app name, not a path, as the third argument.'

work="$(mktemp -d "${TMPDIR:-/tmp}/dmg-to-pkg.XXXXXX")"
mount="$work/mount"
mkdir "$mount"
cleanup() {
    local status=$?
    trap - EXIT
    # Also try to detach when an attach operation failed partway through.
    if ! /usr/bin/hdiutil detach "$mount" -quiet >/dev/null 2>&1; then
        if /sbin/mount | /usr/bin/grep -Fq " on $mount ("; then
            printf 'WARNING: Image is still mounted at %s; temporary files retained.\n' "$mount" >&2
            exit "$status"
        fi
    fi
    /bin/rm -rf "$work"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

printf 'Verifying and mounting DMG...\n'
/usr/bin/hdiutil verify "$input"
/usr/bin/hdiutil attach "$input" -readonly -nobrowse -mountpoint "$mount" -plist > "$work/attach.plist" </dev/null

# Search real directories only; ignore symlinks such as the /Applications shortcut.
# Prune app bundles so embedded helper apps are never selected independently.
apps=()
while IFS= read -r -d '' candidate; do
    if [[ -z "$selection" || "${candidate##*/}" == "$selection" ]]; then
        apps+=("$candidate")
    fi
done < <(/usr/bin/find "$mount" -type d -name '*.app' -prune -print0)

if [[ ${#apps[@]} -ne 1 ]]; then
    printf 'Found %s matching apps.\n' "${#apps[@]}" >&2
    /usr/bin/find "$mount" -type d -name '*.app' -prune -print >&2
    fail 'Select exactly one drag-and-drop app with the third argument. If the DMG contains a vendor installer or PKG, use the vendor deployment instructions instead.'
fi
app="${apps[0]}"
name="${app##*/}"
plist="$app/Contents/Info.plist"
[[ -f "$plist" ]] || fail 'Selected app has no Contents/Info.plist.'
read_key() { /usr/libexec/PlistBuddy -c "Print :$1" "$plist" 2>/dev/null || true; }
bundle_id="$(read_key CFBundleIdentifier)"
short_version="$(read_key CFBundleShortVersionString)"
build_version="$(read_key CFBundleVersion)"
[[ "$bundle_id" =~ ^[A-Za-z0-9][A-Za-z0-9.-]*$ ]] || fail 'Missing or invalid app bundle identifier.'
[[ -n "$short_version" && -n "$build_version" ]] || fail 'App must supply CFBundleShortVersionString and CFBundleVersion for detection.'
package_version="$build_version"
if [[ ! "$package_version" =~ ^[0-9]+(\.[0-9]+)*$ ]]; then
    package_version="$short_version"
fi
[[ "$package_version" =~ ^[0-9]+(\.[0-9]+)*$ ]] || fail 'No numeric app version suitable for the package receipt.'

printf 'Packaging: %s\nBundle ID: %s\nVersion: %s (build %s)\n' "$name" "$bundle_id" "$short_version" "$build_version"
printf 'Copying app; large apps can take several minutes...\n'
mkdir -p "$work/root/Applications"
/usr/bin/ditto --norsrc "$app" "$work/root/Applications/$name"

# Finder metadata and resource forks are forbidden inside signed app bundles.
# Clean the staged copy only; preserve other attributes and the vendor signature.
# Recursive deletion can return nonzero for absent attributes; codesign below
# remains the authoritative check and still aborts if cleanup was insufficient.
printf 'Removing Finder metadata from the temporary app copy...\n'
for attribute in com.apple.FinderInfo com.apple.ResourceFork; do
    /usr/bin/xattr -dr "$attribute" "$work/root/Applications/$name" 2>/dev/null || true
done

# Preserve the vendor app signature; an unsigned original remains unsigned.
if /usr/bin/codesign -d "$app" >/dev/null 2>&1; then
    /usr/bin/codesign --verify --deep --strict "$work/root/Applications/$name" || fail 'App code signature validation failed.'
else
    printf 'NOTE: Source app is unsigned. No signing identity is added.\n'
fi

/usr/bin/pkgbuild --analyze --root "$work/root" "$work/components.plist"
index=0
while /usr/libexec/PlistBuddy -c "Print :$index" "$work/components.plist" >/dev/null 2>&1; do
    # Always target /Applications, even if another copy exists elsewhere.
    /usr/libexec/PlistBuddy -c "Set :$index:BundleIsRelocatable false" "$work/components.plist" 2>/dev/null || \
        /usr/libexec/PlistBuddy -c "Add :$index:BundleIsRelocatable bool false" "$work/components.plist"
    /usr/libexec/PlistBuddy -c "Set :$index:BundleOverwriteAction upgrade" "$work/components.plist" 2>/dev/null || \
        /usr/libexec/PlistBuddy -c "Add :$index:BundleOverwriteAction string upgrade" "$work/components.plist"
    index=$((index + 1))
done
[[ $index -gt 0 ]] || fail 'pkgbuild did not recognize an application bundle.'

/usr/bin/pkgbuild --root "$work/root" \
    --component-plist "$work/components.plist" \
    --identifier "${bundle_id}.intune.pkg" --version "$package_version" \
    --install-location / --ownership recommended "$work/result.pkg"
/usr/sbin/pkgutil --expand "$work/result.pkg" "$work/expanded"
/usr/sbin/pkgutil --payload-files "$work/result.pkg" > "$work/payload.txt"
[[ -s "$work/payload.txt" ]] || fail 'Package payload is empty.'
bytes="$(/usr/bin/stat -f %z "$work/result.pkg")"
[[ "$bytes" -lt 8000000000 ]] || fail 'Package exceeds the conservative 8 GB Intune upload limit.'

# Recheck before publishing; do not overwrite an existing output.
[[ ! -e "$output" && ! -L "$output" ]] || fail "Output appeared during build: $output"
/bin/mv -n "$work/result.pkg" "$output"
[[ ! -f "$work/result.pkg" ]] || fail 'Could not publish output without overwriting a file.'
printf '\nCreated: %s\nSize: %s bytes\n' "$output" "$bytes"
printf 'Intune app type: macOS app (PKG)\n'
printf 'Included app bundle ID: %s\nApp version: %s\nBuild version: %s\n' "$bundle_id" "$short_version" "$build_version"
printf 'Confirm detection values in Intune and test installation on a pilot Mac before broad deployment.\n'
