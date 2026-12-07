# PackPilot

Packages, tests and uploads Intune apps from Windows: `.exe`, `.msi` or `.ps1` as Win32 apps, `.pkg` or `.dmg` as macOS apps.

> **Status:** Intune upload and Mac support are in testing. Use a test tenant or pilot group.

![PackPilot after a passing Sandbox test](docs/screenshots/workspace.png)

## What it does

- **Windows installers:** detects the engine (MSI, Inno Setup, NSIS, WiX Burn, InstallShield and more), silent switches, version, product code and signature. Builds and verifies the `.intunewin` without IntuneWinAppUtil. Tests install, detection and uninstall as SYSTEM in Windows Sandbox.
- **Mac packages:** reads bundle IDs, versions, minimum macOS, Developer ID signature and notarization ticket on Windows. Tests the install and detection on a GitHub-hosted Mac.
- **Intune upload** through Microsoft Graph (Commercial/GCC, GCC High, DoD, China), with app logo and assignments to one or more groups.
- **Deployment kit** for adding the app by hand: portal settings, detection and upload scripts, HTML report.

## Download

`PackPilot.exe` from the [latest release](https://github.com/PresWiFi/PackPilot/releases/latest). Single file, Windows 10/11 x64, no install or admin rights. It's unsigned: at the SmartScreen prompt choose **More info** → **Run anyway**.

## Windows apps

Sandbox testing needs Windows Sandbox (Pro, Enterprise or Education). Turn it on from an admin PowerShell, then restart:

```powershell
Enable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM -All
```

1. Drop the installer on the window and check the fields.
2. **Build.**
3. **Test in Sandbox.** Leave the Sandbox window open until the result shows.
4. If the red button appears, click it: the test found better detection values, or settings changed.
5. **Upload to Intune**, or follow `Deploy\DEPLOYMENT.md` to add it by hand.

| | |
|---|---|
| ![Start screen](docs/screenshots/start.png) | ![Detection tab](docs/screenshots/detection.png) |
| ![Upload to Intune](docs/screenshots/upload.png) | ![Report](docs/screenshots/report.png) |

## Mac apps

The Mac test runs on a GitHub Actions macOS runner, so you need a GitHub account. One-time setup:

1. Create a **private** GitHub repository for the tests (an empty one is fine).
2. Create a [fine-grained token](https://github.com/settings/personal-access-tokens/new): **Only select repositories** → that repository; under **Repository permissions** set **Actions**, **Contents** and **Workflows** to **Read and write**.
3. In PackPilot, on the **macOS** tab, enter the repository as `owner/name` and paste the token. Tick **Remember the token** to keep it (encrypted for your Windows account).

Then for each app:

1. Drop the `.pkg` or `.dmg` on the window. Check the apps listed on the **macOS** tab; Intune uses them to detect the install.
2. **Build.**
3. **Test on a Mac runner.** PackPilot uploads the file to a draft release in your repository, installs it on a fresh Mac, checks signature, Gatekeeper and detection, then deletes the release.
4. **Upload to Intune.**

A test takes 3–5 minutes of the repository's free Actions minutes (macOS counts 10x). GitHub only charges if you've set an Actions spending limit above $0.

## More

Permissions, output files, Intune settings, limits and building from source: **[guide](docs/GUIDE.md)**.

**Network:** PackPilot only connects for Intune upload (Microsoft sign-in and Graph), the Mac runner test (GitHub API, the repository you enter), and the Sandbox's own network access (can be turned off).

**Remove:** delete `PackPilot.exe` and `%LOCALAPPDATA%\PackPilot`.

## License

MIT. Builds on [SwitchHunt](https://github.com/deadarcher/SwitchHunt) ([notices](THIRD-PARTY-NOTICES.md)).
