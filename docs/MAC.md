# PackPilot for Mac

Packages, tests and uploads Intune macOS apps and shell scripts on a Mac: `.pkg`, `.dmg`, and `.sh`, `.zsh`, `.bash` or `.command` scripts. It also packages and uploads Windows apps (`.exe`, `.msi`, `.ps1`) as Win32 apps, without testing them.

> **Status:** in testing. Use a test tenant or pilot group, and [open an issue](https://github.com/PresWiFi/PackPilot/issues) if something goes wrong.

## What it does

- **DMG to PKG:** a drag-and-drop `.dmg` is turned into an unsigned component `.pkg` that installs the app to /Applications, using the bundled `Bash/Convert-DmgToIntunePkg.sh`. The app keeps its own code signature. **Convert a folder of DMGs** runs `Bash/Convert-DmgDirectoryToIntunePkg.sh` on a folder (recursive; each `.pkg` goes beside its `.dmg`). Untick **Convert DMGs to PKG** to upload a DMG as is.
- **Reads the package:** apps Intune detects (bundle ID, version, path), minimum macOS, architectures, install scripts, Developer ID signature and stapled notarization ticket.
- **Tests on this Mac:** checks the signature and Gatekeeper (`pkgutil`, `spctl`, `codesign`, `stapler` if the developer tools are installed), installs it as root (`installer -pkg`, or copies each `.app` to /Applications for a DMG), then checks each bundle ID and version the way Intune does. By default it removes the app bundles it installed and forgets the package receipt afterwards; files that install scripts put elsewhere stay.
- **Shell scripts:** a script becomes an Intune macOS shell script (Devices > Scripts > macOS) with its run-as account (root or signed-in user), frequency, retries and notification setting. PackPilot checks for a `#!` line (Intune needs one), CRLF line endings and a byte order mark (both removed when it builds), and `sudo` or `read`, which don't work under Intune. The test runs the script on this Mac as root or as you, with a syntax check first for sh, bash and zsh, and passes when it exits with 0. The script makes its real changes to the Mac, and nothing is undone.
- **Scripts in Company Portal:** Intune shell scripts can't be offered in Company Portal, so set **Deliver as** to **App for Company Portal**. PackPilot builds a `.pkg` with `pkgbuild` that runs the script as root in its postinstall step, installs a small marker file in `/Library/Application Support/PackPilot/Scripts`, and leaves a package receipt (the **Package ID**). It uploads as a macOS app (PKG) whose detection is that receipt, so you can assign it as Available. The script runs once per Mac: raise the version to roll out a changed script, or run `sudo pkgutil --forget <package ID>` on a Mac to run it there again. The test installs the `.pkg` and checks the receipt.
- **Uploads to Intune** as a macOS app (PKG) or (DMG), or a macOS shell script, through Microsoft Graph (Commercial/GCC, GCC High, DoD, China), with logo and assignments. Sign-in asks for `DeviceManagementApps.ReadWrite.All`, `Group.Read.All` and `DeviceManagementConfiguration.ReadWrite.All` (for scripts); an admin consents once.
- **Windows apps:** drop an `.exe`, `.msi` or `.ps1`. PackPilot reads it on the Mac the way PackPilot for Windows does: the setup engine and its silent switches, the version info, MSI properties (product code, platform, icon), and the Authenticode signature (hash and signer checked; the chain is checked against the Mac's trusted roots). Set the install arguments, detection and uninstall in the **Windows install** card, then build the `.intunewin` and upload it as a Win32 app.
- **Test Windows apps on GitHub:** a Mac can't run Windows Sandbox, so **Test on a GitHub Windows runner** runs the same test on a fresh GitHub-hosted Windows machine: unpack the `.intunewin`, detect, install as SYSTEM, detect, uninstall, detect. PackPilot puts the package in a draft release in a private repository you choose, starts the workflow (`.github/workflows/packpilot-windows-test.yml`, added for you), downloads the results into the project and deletes the release. Like a Sandbox test, it reports the app's real Programs and Features name and version and offers to use them for detection and uninstall.
  - Setup: create a private repository, then a [fine-grained token](https://github.com/settings/personal-access-tokens/new) for that repository only with **Contents**, **Actions** and **Workflows** set to **Read and write**. Enter both under the Test button; the token is kept in your Keychain.
  - Runners: `windows-2025` (default) and `windows-2022` are Windows Server; `windows-11-arm` is Windows 11 on ARM (x64 installers run emulated). They come with software preinstalled: if the app is already there, the test says so instead of failing the detection rule.
  - Cost: a test takes about 3–10 of the repository's free Actions minutes, counted 2x for Windows. GitHub only charges if you've set a spending limit above $0. Run logs stay in the repository's Actions history.
- **Deployment kit and report:** `Deploy/DEPLOYMENT.md` (admin center steps), `Deploy/intune-app.json`, `Report.html`.

## Install

Download `PackPilot-mac-<version>-arm64.zip` (Apple Silicon) or `-x64.zip` (Intel) from the [latest release](https://github.com/PresWiFi/PackPilot/releases/latest), then:

```sh
unzip PackPilot-mac-*-arm64.zip
xattr -cr PackPilot.app            # the app is not notarized, so remove the download quarantine
mv PackPilot.app /Applications/
```

macOS 12 or later. A build made on Linux or Windows (`./build-mac.sh` writes a `.tar.gz` there) also needs `codesign --force --deep --sign - PackPilot.app` once, because Apple Silicon only runs signed code.

## How to use

1. Drop a `.pkg` or `.dmg` on the window. For a DMG with several apps, pick the one to package.
2. Check the name, version, bundle IDs and minimum macOS. For a script: the run-as account, frequency and retries.
3. **Build.**
4. **Test on this Mac.** macOS asks for your password to install (and again to remove). If the app is already installed, the test says so: remove it first, or test on another Mac. A script that runs as root also asks for your password.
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
- The Windows runner is Windows Server (or Windows 11 on ARM), not a clean Windows 10/11 x64 PC; a few installers behave differently there. Signatures whose root certificate isn't in the Mac's trust store show as "not checked"; MSIs with an extended signature (`MsiDigitalSignatureEx`) aren't hash-checked.
- The test runs on your Mac, not a clean one. Software already installed can change the result.
- Intune has no uninstall for macOS PKG/DMG apps, so uninstall isn't tested.
- A script test runs the script once. Frequency and retries only happen in Intune.
- A script delivered as an app always runs as root, and Reinstall in Company Portal doesn't run it again once the receipt is there.
