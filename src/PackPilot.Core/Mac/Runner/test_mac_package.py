#!/usr/bin/env python3
"""PackPilot Mac test: runs on a throwaway macOS machine (a GitHub Actions macOS runner).

Checks a .pkg or .dmg the way a Mac would see it from Intune:
  Gatekeeper and signature checks, the notarization ticket, a real install (installer -pkg, or copying the .app
  bundles to /Applications like Intune does for a DMG), then whether each expected bundle ID is installed at the
  expected version - the same check Intune uses to report the app as installed.

Usage: test_mac_package.py <file> <expected.json> <out folder>
expected.json: {"kind": "pkg"|"dmg", "apps": [{"id", "version", "path"}], "ignoreVersion": bool, "minimumOs": "12.0"}
Writes <out>/result.json and <out>/install.log.
"""
import json
import os
import platform
import plistlib
import subprocess
import sys
import time

FILE, EXPECTED, OUT = sys.argv[1], sys.argv[2], sys.argv[3]
os.makedirs(OUT, exist_ok=True)
expected = json.load(open(EXPECTED))
kind = expected.get("kind", "pkg")
steps = []
log_lines = []


def run(cmd, timeout=1800):
    """Runs a command; returns (exit code, combined output)."""
    try:
        p = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout)
        out = (p.stdout + p.stderr).strip()
        code = p.returncode
    except subprocess.TimeoutExpired:
        out, code = f"timed out after {timeout}s", 124
    log_lines.append(f"$ {' '.join(cmd)}\n{out}\n(exit {code})\n")
    return code, out


def step(name, ok, detail, counts=True):
    steps.append({"Step": name, "Ok": bool(ok), "Detail": detail.strip()[:2000], "Counts": counts})


def short(text, lines=6):
    return "\n".join(text.strip().splitlines()[:lines])


def version_tuple(v):
    parts = []
    for p in v.replace("-", ".").split("."):
        digits = "".join(c for c in p if c.isdigit())
        parts.append(int(digits) if digits else 0)
    return tuple(parts)


def bundle_info(app_path):
    try:
        with open(os.path.join(app_path, "Contents", "Info.plist"), "rb") as f:
            pl = plistlib.load(f)
        return pl.get("CFBundleIdentifier", ""), pl.get("CFBundleShortVersionString") or pl.get("CFBundleVersion", "")
    except Exception:
        return "", ""


def find_app(bundle_id, hint):
    """The expected path first, then Spotlight, then a scan of the usual app folders."""
    if hint and os.path.isdir(hint) and bundle_info(hint)[0] == bundle_id:
        return hint
    code, out = run(["mdfind", f"kMDItemCFBundleIdentifier == '{bundle_id}'"], timeout=60)
    for line in out.splitlines():
        if line.endswith(".app") and bundle_info(line)[0] == bundle_id:
            return line
    for root in ["/Applications", "/Library", "/usr/local", os.path.expanduser("~/Applications")]:
        for dirpath, dirnames, _ in os.walk(root):
            if dirpath.count(os.sep) - root.count(os.sep) > 4:
                dirnames[:] = []
                continue
            for d in list(dirnames):
                if d.endswith(".app"):
                    full = os.path.join(dirpath, d)
                    if bundle_info(full)[0] == bundle_id:
                        return full
                    dirnames.remove(d)
    return None


mac_version = platform.mac_ver()[0]
arch = platform.machine()
where = f"GitHub macOS runner (macOS {mac_version}, {arch})"
minimum = expected.get("minimumOs", "")
if minimum:
    ok = version_tuple(mac_version) >= version_tuple(minimum)
    step("macOS version", ok, f"Runner has macOS {mac_version}; the app needs {minimum} or later."
         + ("" if ok else " Pick a newer runner image; this result can't say whether the app works."), counts=False)

# Runner images come with software preinstalled (Python, browsers, ...). An app that is already there makes the
# detection result meaningless, and macOS skips installing a bundle older than the one on disk.
preinstalled = {}
for app in expected.get("apps", []):
    found = find_app(app.get("id", ""), app.get("path", ""))
    if found:
        preinstalled[app.get("id", "")] = (found, bundle_info(found)[1])
        step(f"Already on the runner: {app.get('id', '')}", False,
             f"{found} (version {bundle_info(found)[1]}) was installed before the test, so detection below may see that copy, "
             "and macOS skips installing an older version over a newer one. Try another runner image, or test on a clean Mac.", counts=False)

install_output = ""
started = time.time()

if kind == "pkg":
    code, out = run(["pkgutil", "--check-signature", FILE])
    step("Package signature", code == 0, short(out, 8))
    code, out = run(["spctl", "--assess", "--type", "install", "-vv", FILE])
    step("Gatekeeper", code == 0, short(out))
    code, out = run(["xcrun", "stapler", "validate", FILE])
    step("Notarization ticket stapled", code == 0, short(out), counts=False)
    code, out = run(["sudo", "installer", "-pkg", FILE, "-target", "/", "-verboseR"])
    install_output = out
    step("Install (installer -pkg)", code == 0, f"exit {code} after {int(time.time() - started)}s\n" + short(out, 10))
else:
    mount = "/tmp/packpilot-dmg"
    os.makedirs(mount, exist_ok=True)
    code, out = run(["spctl", "--assess", "--type", "open", "--context", "context:primary-signature", "-vv", FILE])
    step("Disk image Gatekeeper", code == 0, short(out), counts=False)
    code, out = run(["hdiutil", "attach", "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mount, FILE])
    step("Mount disk image", code == 0, short(out))
    apps = sorted(d for d in os.listdir(mount) if d.endswith(".app")) if code == 0 else []
    if code == 0 and not apps:
        step("Apps in disk image", False, "No .app bundles at the top of the disk image; Intune's DMG app type needs one.")
    for app in apps:
        src = os.path.join(mount, app)
        c, o = run(["codesign", "--verify", "--deep", "--strict", "--verbose=2", src])
        step(f"Code signature: {app}", c == 0, short(o))
        c, o = run(["spctl", "--assess", "--type", "execute", "-vv", src])
        step(f"Gatekeeper: {app}", c == 0, short(o))
        c, o = run(["xcrun", "stapler", "validate", src])
        step(f"Notarization ticket stapled: {app}", c == 0, short(o), counts=False)
    # What Intune does with a DMG: copy each .app to /Applications.
    copied = []
    for app in apps:
        c, o = run(["sudo", "ditto", os.path.join(mount, app), os.path.join("/Applications", app)])
        install_output += o
        copied.append(f"{app}: exit {c}")
        if c != 0:
            step(f"Copy {app} to /Applications", False, o)
    if apps:
        step("Install (copy apps to /Applications)", all(x.endswith("exit 0") for x in copied),
             f"{'; '.join(copied)} after {int(time.time() - started)}s")
    run(["hdiutil", "detach", mount, "-force"])

# Detection: each expected bundle ID installed, at the expected version unless versions are ignored.
ignore_version = expected.get("ignoreVersion", False)
for app in expected.get("apps", []):
    bid, want, hint = app.get("id", ""), app.get("version", ""), app.get("path", "")
    found = find_app(bid, hint)
    if not found:
        step(f"Detection: {bid}", False, f"Not installed. Expected at {hint or '(no path)'}. Intune would report the install as failed.")
        continue
    _, have = bundle_info(found)
    if bid in preinstalled and preinstalled[bid] == (found, have):
        step(f"Detection: {bid}", False, f"Only the copy that was already on the runner was found ({found}, version {have}); "
             "this test can't show whether the package installs it.", counts=False)
        continue
    if ignore_version or not want:
        step(f"Detection: {bid}", True, f"Installed at {found} (version {have}; version not checked).")
    else:
        ok = version_tuple(have) >= version_tuple(want)
        step(f"Detection: {bid}", ok, f"Installed at {found}, version {have} (expected {want})."
             + ("" if ok else " Intune would not see the expected version: fix the version, or turn on Ignore app version."))
    c, o = run(["codesign", "--verify", "--deep", "--strict", found])
    step(f"Installed app signature: {os.path.basename(found)}", c == 0, short(o) or "valid on disk", counts=False)

# The installer log for the time of this test.
c, o = run(["log", "show", "--style", "compact", "--last", f"{int(time.time() - started) + 60}s",
            "--predicate", 'process == "installd" OR process == "installer" OR process == "package_script_service"'], timeout=120)
with open(os.path.join(OUT, "install.log"), "w") as f:
    f.write(install_output + "\n\n" + o)
with open(os.path.join(OUT, "commands.log"), "w") as f:
    f.write("\n".join(log_lines))

counted = [s for s in steps if s["Counts"]]
warnings = [s for s in steps if not s["Counts"] and not s["Ok"]]
verdict = "FAIL" if any(not s["Ok"] for s in counted) or not counted else ("PASS (with warnings)" if warnings else "PASS")
result = {
    "Verdict": verdict,
    "Where": where,
    "RunAt": time.strftime("%Y-%m-%d %H:%M:%S UTC", time.gmtime()),
    "Steps": [{"Step": s["Step"], "Ok": s["Ok"], "Detail": s["Detail"]} for s in steps],
    "InstallOutput": install_output[-20000:],
}
with open(os.path.join(OUT, "result.json"), "w") as f:
    json.dump(result, f, indent=2)
print(json.dumps(result, indent=2))
