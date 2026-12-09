# PackPilot for Mac

Packages, tests and uploads Intune macOS apps on a Mac: `.pkg` and `.dmg`.

> **Status:** in testing, not released yet. Use a test tenant or pilot group.

## What it does

- **DMG to PKG:** a drag-and-drop `.dmg` is turned into an unsigned component `.pkg` that installs the app to /Applications, using the bundled `Bash/Convert-DmgToIntunePkg.sh`. The app keeps its own code signature. **Convert a folder of DMGs** runs `Bash/Convert-DmgDirectoryToIntunePkg.sh` on a folder (recursive; each `.pkg` goes beside its `.dmg`). Untick **Convert DMGs to PKG** to upload a DMG as is.
- **Reads the package:** apps Intune detects (bundle ID, version, path), minimum macOS, architectures, install scripts, Developer ID signature and stapled notarization ticket.
- **Tests on this Mac:** checks the signature and Gatekeeper (`pkgutil`, `spctl`, `codesign`, `stapler` if the developer tools are installed), installs it as root (`installer -pkg`, or copies each `.app` to /Applications for a DMG), then checks each bundle ID and version the way Intune does. By default it removes the app bundles it installed and forgets the package receipt afterwards; files that install scripts put elsewhere stay.
- **Uploads to Intune** as a macOS app (PKG) or (DMG) through Microsoft Graph (Commercial/GCC, GCC High, DoD, China), with logo and assignments.
- **Deployment kit and report:** `Deploy/DEPLOYMENT.md` (admin center steps), `Deploy/intune-app.json`, `Report.html`.

## Install

Build it (below), then on the Mac:

```sh
tar -xzf PackPilot-mac-0.1.0-arm64.tar.gz      # or unzip the .zip built on a Mac
xattr -cr PackPilot.app
codesign --force --deep --sign - PackPilot.app   # only for a build made on Linux or Windows
mv PackPilot.app /Applications/
```

Apple Silicon only runs signed code, so a build made off the Mac needs the ad-hoc `codesign` line once. macOS 12 or later.

## How to use

1. Drop a `.pkg` or `.dmg` on the window. For a DMG with several apps, pick the one to package.
2. Check the name, version, bundle IDs and minimum macOS.
3. **Build.**
4. **Test on this Mac.** macOS asks for your password to install (and again to remove). If the app is already installed, the test says so: remove it first, or test on another Mac.
5. **Upload to Intune.**

Projects go to `~/Downloads/PackPilot/<App>_<Version>/`; converted packages to `~/Downloads/PackPilot/Converted/`. Settings: `~/Library/Application Support/PackPilot/settings.json`.

## Build from source

Needs the .NET 8 SDK (`brew install --cask dotnet-sdk` on a Mac). From the repository root:

```sh
./build-mac.sh            # Apple Silicon: dist/PackPilot.app and an archive
./build-mac.sh osx-x64    # Intel
```

On a Mac the script also ad-hoc signs the app. The code is in `src/PackPilot.Mac` (Avalonia window, local test, DMG conversion) and shares `src/PackPilot.Core` (package reading, encryption, Intune upload) with the Windows app.

## Limits

- Intune's minimum macOS setting stops at 14; newer minimums are sent as 14.
- The test runs on your Mac, not a clean one. Software already installed can change the result.
- Intune has no uninstall for macOS PKG/DMG apps, so uninstall isn't tested.
