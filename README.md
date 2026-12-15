# PackPilot

Packages, tests and uploads Intune Win32 apps from Windows: `.exe`, `.msi` or `.ps1`.

For Mac apps (`.pkg`, `.dmg`) and shell scripts use **[PackPilot for Mac](docs/MAC.md)**, which runs on a Mac and tests the install there. It can also package and upload Windows apps; testing them still needs this Windows app.

> **Status:** Intune upload is in testing. Use a test tenant or pilot group.

![PackPilot after a passing Sandbox test](docs/screenshots/workspace.png)

## What it does

- **Windows installers:** detects the engine (MSI, Inno Setup, NSIS, WiX Burn, InstallShield and more), silent switches, version, product code and signature. Builds and verifies the `.intunewin` without IntuneWinAppUtil. Tests install, detection and uninstall as SYSTEM in Windows Sandbox.
- **Intune upload** through Microsoft Graph (Commercial/GCC, GCC High, DoD, China), with app logo and assignments to one or more groups.
- **Deployment kit** for adding the app by hand: portal settings, detection and upload scripts, HTML report.

## Download

`PackPilot.exe` from the [latest release](https://github.com/PresWiFi/PackPilot/releases/latest). Single file, Windows 10/11 x64, no install or admin rights. It's unsigned: at the SmartScreen prompt choose **More info** → **Run anyway**.

## How to use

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

## More

Permissions, output files, Intune settings, limits and building from source: **[guide](docs/GUIDE.md)**.

**Network:** PackPilot only connects for Intune upload (Microsoft sign-in and Graph) and the Sandbox's own network access (can be turned off).

**Remove:** delete `PackPilot.exe` and `%LOCALAPPDATA%\PackPilot`.

## License

MIT. Builds on [SwitchHunt](https://github.com/deadarcher/SwitchHunt) ([notices](THIRD-PARTY-NOTICES.md)).
