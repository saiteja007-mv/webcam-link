#!/usr/bin/env python3
"""Package, check and upload the Webcam Link iPhone app for the App Store, without a Mac. Run in WSL.

  python3 /mnt/d/Projects/iphone-cam/scripts/appstore.py build --build-number 6
  python3 /mnt/d/Projects/iphone-cam/scripts/appstore.py validate [IPA]    # default: newest IPA
  python3 /mnt/d/Projects/iphone-cam/scripts/appstore.py upload [IPA]      # needs the App Store Connect app record

build: release `xtool dev build` (scripts/build-ios.sh), then on a copy of the .app: clean bundle id, build number,
compiled icon catalog (ios/Resources/compiled), Xcode's DT* keys, the real SDK version in LC_BUILD_VERSION, an
IOS_APP_STORE profile and an rcodesign signature with the EXISTING Apple Distribution certificate. The IPA goes to
~/work/iphone-cam/appstore (0600), never to /mnt or git.
upload: App Store Connect build-upload API (buildUploads -> buildUploadFiles -> PUT parts -> commit), then waits
for processing and prints Apple's errors verbatim.

Signing and the API key come from ota.py (~/.config/adhoc); this script never creates a distribution certificate
(team cap 3) and never prints the key, a JWT or profile contents.

ios/Resources/compiled/ is actool output for ios/Resources/Assets.xcassets. Remake it after changing the icon,
either with Apple's actool (.github/workflows/ios-assets.yml) or with the Linux actool, which App Store processing
accepts (omarchy-apple-dev FINDINGS.md item 38):
  ~/omarchy-apple-dev/tools/darwin-tools/.build/release/actool <copy of Assets.xcassets> --compile <out> \
    --platform iphoneos --minimum-deployment-target 26.0 --app-icon AppIcon \
    --output-partial-info-plist <out>/partial.plist --target-device iphone --target-device ipad
"""
import argparse
import base64
import hashlib
import json
import os
import plistlib
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path

sys.path.insert(0, "/mnt/d/Home-lab/ios-app-wt/ota/scripts")
import ota  # noqa: E402  (config, api, profile_plist, rcodesign, package, write_private, private_dir)
from cryptography import x509  # noqa: E402
from cryptography.hazmat.primitives import serialization  # noqa: E402

REPO = Path(__file__).resolve().parent.parent
BUNDLE_ID = "com.saiteja.webcamlink"
BUNDLE_RES = "8J6L2N7KP2"  # App Store Connect bundleIds id of BUNDLE_ID
PROFILE_NAME = "Webcam Link App Store"
APP = Path.home() / "work/iphone-cam/ios/xtool/IPhoneCam.app"
OUT = Path.home() / "work/iphone-cam/appstore"
COMPILED = REPO / "ios/Resources/compiled"
SDK = Path.home() / ".swiftpm/swift-sdks/darwin.artifactbundle/Developer/Platforms/iPhoneOS.platform/Developer/SDKs/iPhoneOS.sdk"
# The Xcode release that shipped each SDK build (DTXcode, DTXcodeBuild). xtool keeps only the SDK, not Xcode's
# version.plist, so this maps it. 24A430 = iOS 27.0 SDK in Xcode 27.0 (27A266a), xcodereleases.com, 2026-09-14.
# A new SDK must be added here with its real Xcode build; never reuse another SDK's values.
XCODE_FOR_SDK = {"24A430": ("2700", "27A266a")}
# BuildMachineOSBuild: no Mac builds this; 25G72 is macOS 26.6, the oldest macOS Xcode 27.0 runs on.
BUILD_MACHINE_OS = "25G72"
USAGE_KEYS = ("NSCameraUsageDescription", "NSMicrophoneUsageDescription", "NSLocalNetworkUsageDescription",
              "NSPhotoLibraryAddUsageDescription")
MIN_BUILD = 6  # builds 1-5 were Ad Hoc/OTA; App Store build numbers start at 6 and must only go up


def sdk_keys():
    settings = json.loads((SDK / "SDKSettings.json").read_text())
    build = plistlib.loads((SDK / "System/Library/CoreServices/SystemVersion.plist").read_bytes())["ProductBuildVersion"]
    if build not in XCODE_FOR_SDK:
        sys.exit(f"SDK build {build} is not in XCODE_FOR_SDK; add its real Xcode version and build first")
    xcode, xcode_build = XCODE_FOR_SDK[build]
    return {"DTPlatformName": "iphoneos", "DTPlatformVersion": settings["Version"], "DTPlatformBuild": build,
            "DTSDKName": settings["CanonicalName"], "DTSDKBuild": build, "DTXcode": xcode, "DTXcodeBuild": xcode_build,
            "DTCompiler": "com.apple.compilers.llvm.clang.1_0", "BuildMachineOSBuild": BUILD_MACHINE_OS}


def vnum(s):
    """'27.0' -> Mach-O packed version (xxxx.yy.zz)."""
    p = [int(x) for x in (s.split(".") + ["0", "0"])[:3]]
    return p[0] << 16 | p[1] << 8 | p[2]


def vstr(n):
    return f"{n >> 16}.{n >> 8 & 0xff}" + (f".{n & 0xff}" if n & 0xff else "")


def load_commands(data):
    """{cmd: offset} of a thin arm64 Mach-O (first of each kind)."""
    magic, cputype = struct.unpack_from("<Ii", data, 0)
    if magic != 0xFEEDFACF or cputype != 0x0100000C:
        raise ValueError("not a thin arm64 Mach-O")
    cmds, off = {}, 32
    for _ in range(struct.unpack_from("<I", data, 16)[0]):
        cmd, size = struct.unpack_from("<II", data, off)
        cmds.setdefault(cmd, off)
        off += size
    return cmds


def build_version(data):
    """(platform, minos, sdk) of LC_BUILD_VERSION."""
    return struct.unpack_from("<III", data, load_commands(data)[0x32] + 8)


def signature_blobs(data):
    """{magic: [blob bytes]} of the embedded code signature (CodeDirectory 0xfade0c02, entitlements 0xfade7171,
    CMS 0xfade0b01)."""
    off = load_commands(data).get(0x1D)
    if off is None:
        return {}
    dataoff, size = struct.unpack_from("<II", data, off + 8)
    sb = data[dataoff:dataoff + size]
    blobs = {}
    for i in range(struct.unpack_from(">I", sb, 8)[0]):
        boff = struct.unpack_from(">I", sb, 12 + 8 * i + 4)[0]
        magic, length = struct.unpack_from(">II", sb, boff)
        blobs.setdefault(magic, []).append(sb[boff:boff + length])
    return blobs


def slot_matches(cd, slot, content):
    """Does CodeDirectory special slot `slot` (1 Info.plist, 3 CodeResources) hold the hash of `content`?"""
    hash_off = struct.unpack_from(">I", cd, 16)[0]
    n_special = struct.unpack_from(">I", cd, 24)[0]
    size, algo = cd[36], {1: "sha1", 2: "sha256", 3: "sha256", 4: "sha384"}[cd[37]]  # 3 = truncated sha256
    start = hash_off - slot * size
    return slot <= n_special and cd[start:start + size] == hashlib.new(algo, content).digest()[:size]


def distribution_cert():
    """The Apple Distribution certificate ota.py already made. Never makes one: the team may have only 3."""
    c = ota.config()
    cert_f = ota.CONF / "dist-cert.pem"
    if not (c.get("cert_id") and cert_f.exists() and (ota.CONF / "dist-key.pem").exists()):
        sys.exit("no Apple Distribution certificate + key in ~/.config/adhoc; this script will not create one")
    cert = x509.load_pem_x509_certificate(cert_f.read_bytes())
    if ota.expires_in_days(cert.not_valid_after) < 1:
        sys.exit("the Apple Distribution certificate has expired; renew it deliberately (team cap 3), then rerun")
    return cert


def app_store_profile(cert):
    """IOS_APP_STORE profile for BUNDLE_ID with the existing certificate: cached, else an active one with our
    name from the portal, else a new one."""
    f = ota.private_dir(ota.CONF / "profiles") / f"appstore-{BUNDLE_ID}.mobileprovision"
    der = cert.public_bytes(serialization.Encoding.DER)

    def good(p):
        return (ota.expires_in_days(p["ExpirationDate"]) > ota.RENEW_DAYS and der in p["DeveloperCertificates"]
                and p["Entitlements"]["application-identifier"].endswith("." + BUNDLE_ID)
                and "ProvisionedDevices" not in p and not p.get("ProvisionsAllDevices"))

    if f.exists() and good(ota.profile_plist(f.read_bytes())):
        return f
    ident = ota.api("GET", f"/bundleIds/{BUNDLE_RES}")["data"]["attributes"]["identifier"]
    if ident != BUNDLE_ID:
        sys.exit(f"bundleIds/{BUNDLE_RES} is {ident}, expected {BUNDLE_ID}")
    q = urllib.parse.quote(PROFILE_NAME)
    for old in ota.api("GET", f"/profiles?filter[name]={q}&filter[profileType]=IOS_APP_STORE")["data"]:
        data = base64.b64decode(old["attributes"]["profileContent"])
        if old["attributes"]["profileState"] == "ACTIVE" and good(ota.profile_plist(data)):
            ota.write_private(f, data)
            return f
        ota.api("DELETE", f"/profiles/{old['id']}")  # ours by name, but expired or without our certificate
    r = ota.api("POST", "/profiles", {"data": {
        "type": "profiles", "attributes": {"name": PROFILE_NAME, "profileType": "IOS_APP_STORE"},
        "relationships": {
            "bundleId": {"data": {"type": "bundleIds", "id": BUNDLE_RES}},
            "certificates": {"data": [{"type": "certificates", "id": ota.config()["cert_id"]}]}}}})
    ota.write_private(f, base64.b64decode(r["data"]["attributes"]["profileContent"]))
    print(f"made App Store profile '{PROFILE_NAME}'")
    return f


def build(a):
    if a.build_number < MIN_BUILD:
        sys.exit(f"--build-number must be {MIN_BUILD} or more, and higher than every earlier upload")
    cert = distribution_cert()  # fail before the long build
    subprocess.run(["bash", str(REPO / "scripts/build-ios.sh")], env={**os.environ, "CONFIGURATION": "release"},
                   check=True)
    stage = ota.private_dir(OUT) / ".stage"
    shutil.rmtree(stage, ignore_errors=True)
    app = stage / APP.name
    shutil.copytree(APP, app, symlinks=True)
    if any(app.glob("Frameworks/*")) or any(app.glob("PlugIns/*")):
        sys.exit("the app now embeds frameworks or extensions: sign each first (see ota.sign) before using this")

    info_f = app / "Info.plist"
    info = plistlib.loads(info_f.read_bytes())
    info["CFBundleIdentifier"] = re.sub(r"^XTL-[A-Z0-9]+\.", "", info["CFBundleIdentifier"])
    if info["CFBundleIdentifier"] != BUNDLE_ID:
        sys.exit(f"bundle id is {info['CFBundleIdentifier']}, expected {BUNDLE_ID}")
    info["CFBundleVersion"] = str(a.build_number)
    # The compiled catalog replaces xtool's loose icon: its partial plist sets CFBundleIcons(+~ipad) with
    # CFBundleIconName; xtool's legacy CFBundleIconFile and 1024 px AppIcon.png are not part of an Xcode build.
    info.update(plistlib.loads((COMPILED / "partial.plist").read_bytes()))
    info.pop("CFBundleIconFile", None)
    (app / "AppIcon.png").unlink(missing_ok=True)
    for f in COMPILED.iterdir():
        if f.name != "partial.plist":
            shutil.copy(f, app / f.name)
    keys = sdk_keys()
    info.update(keys)
    info["UIRequiredDeviceCapabilities"] = ["arm64"]
    info["CFBundleSupportedPlatforms"] = ["iPhoneOS"]
    # iPhone only (no iPad to take the 13-inch screenshots App Store review requires). Must change before the
    # first release: Apple never lets a released app drop iPad support.
    info["UIDeviceFamily"] = [1]
    for k in ("CFBundleIcons~ipad", "UISupportedInterfaceOrientations~ipad"):
        info.pop(k, None)
    info_f.write_bytes(plistlib.dumps(info, fmt=plistlib.FMT_BINARY))

    # xtool's Linux link writes the deployment target into LC_BUILD_VERSION's sdk field (xtool #351); App Store
    # processing reads the SDK from there (ITMS-90725). Record the SDK the app was actually compiled against.
    exe = app / info["CFBundleExecutable"]
    data = bytearray(exe.read_bytes())
    platform, minos, sdk = build_version(data)
    if platform != 2 or vstr(minos) != info["MinimumOSVersion"]:
        sys.exit(f"LC_BUILD_VERSION platform {platform} minos {vstr(minos)} != iOS {info['MinimumOSVersion']}")
    struct.pack_into("<I", data, load_commands(data)[0x32] + 16, vnum(keys["DTPlatformVersion"]))
    exe.write_bytes(data)

    prof = app_store_profile(cert)
    shutil.copy(prof, app / "embedded.mobileprovision")
    granted = ota.profile_plist(prof.read_bytes())["Entitlements"]
    if granted.get("get-task-allow"):
        sys.exit("the App Store profile grants get-task-allow; refusing")
    # As Xcode signs for App Store: identity, beta-reports-active, get-task-allow explicitly false (no debugger
    # attach), no keychain groups (the app's keychain items use the default group, its application-identifier).
    ents = {k: granted[k] for k in ("application-identifier", "com.apple.developer.team-identifier",
                                    "beta-reports-active") if k in granted}
    ents["get-task-allow"] = False
    ents_f = stage / "appstore.entitlements"
    ents_f.write_bytes(plistlib.dumps(ents))
    ota.rcodesign(app, "--entitlements-xml-file", str(ents_f))

    ipa = OUT / f"WebcamLink-{info['CFBundleShortVersionString']}-{a.build_number}.ipa"
    ipa.unlink(missing_ok=True)
    ota.package(app, ipa)
    print(f"built {ipa} ({ipa.stat().st_size} bytes): {BUNDLE_ID} {info['CFBundleShortVersionString']} "
          f"({a.build_number}), {keys['DTSDKName']} {keys['DTSDKBuild']}, Xcode {keys['DTXcodeBuild']}")
    if validate(argparse.Namespace(ipa=ipa)):
        sys.exit(1)


def newest_ipa(ipa):
    if ipa:
        return Path(ipa)
    ipas = sorted(OUT.glob("*.ipa"), key=lambda p: p.stat().st_mtime)
    if not ipas:
        sys.exit(f"no IPA in {OUT}; run `appstore.py build` first")
    return ipas[-1]


def validate(a):
    """Offline checks for the App Store errors we can predict. Returns the number of failures."""
    ipa = newest_ipa(a.ipa)
    fails = []

    def check(ok, msg):
        print(("ok   " if ok else "FAIL ") + msg)
        if not ok:
            fails.append(msg)

    print(f"== validate {ipa}")
    check(ipa.stat().st_mode & 0o077 == 0, "IPA is private (0600)")
    with tempfile.TemporaryDirectory(dir=ota.private_dir(OUT)) as tmp, zipfile.ZipFile(ipa) as z:
        names = z.namelist()
        apps = {n.split("/")[1] for n in names if n.startswith("Payload/") and n.split("/")[1].endswith(".app")}
        check(len(apps) == 1 and all(n.startswith("Payload/") for n in names), "one .app under Payload/, nothing else")
        z.extractall(tmp)
        app = Path(tmp) / "Payload" / apps.pop()
        info = plistlib.loads((app / "Info.plist").read_bytes())
        exe_name = info.get("CFBundleExecutable", "")
        zexe = z.getinfo(f"Payload/{app.name}/{exe_name}")
        check(zexe.external_attr >> 16 & 0o111 != 0, f"{exe_name} is executable in the IPA")

        # Info.plist
        bid = info.get("CFBundleIdentifier", "")
        check(bid == BUNDLE_ID and "XTL-" not in bid, f"bundle id {bid} (no XTL- prefix)")
        check(bool(info.get("CFBundleShortVersionString")), f"version {info.get('CFBundleShortVersionString')}")
        bn = info.get("CFBundleVersion", "")
        check(bn.isdigit() and int(bn) >= MIN_BUILD, f"build number {bn} >= {MIN_BUILD}")
        expected = sdk_keys()
        for k, v in expected.items():
            check(info.get(k) == v, f"{k} = {info.get(k)!r}" + ("" if info.get(k) == v else f" (expected {v!r})"))
        check("arm64" in info.get("UIRequiredDeviceCapabilities", []), "UIRequiredDeviceCapabilities has arm64")
        check(info.get("CFBundleSupportedPlatforms") == ["iPhoneOS"], "CFBundleSupportedPlatforms [iPhoneOS]")
        check(info.get("ITSAppUsesNonExemptEncryption") is False, "ITSAppUsesNonExemptEncryption false")
        for k in USAGE_KEYS:
            check(len(info.get(k, "")) > 20, f"{k} present")
        check("_iphonecam._tcp" in info.get("NSBonjourServices", []), "NSBonjourServices has _iphonecam._tcp")
        icons = info.get("CFBundleIcons", {}).get("CFBundlePrimaryIcon", {})
        check(icons.get("CFBundleIconName") == "AppIcon", "CFBundleIcons names AppIcon (asset catalog)")
        print(f"note UIDeviceFamily {info.get('UIDeviceFamily')}" + (" (iPad included: needs 13-inch iPad "
              "screenshots)" if 2 in info.get("UIDeviceFamily", []) else ""))

        # Asset catalog and privacy manifest
        car = (app / "Assets.car").read_bytes() if (app / "Assets.car").exists() else b""
        check(car.startswith(b"BOMStore") and b"AppIcon" in car, "Assets.car present with an AppIcon rendition")
        pm_f = app / "PrivacyInfo.xcprivacy"
        pm = plistlib.loads(pm_f.read_bytes()) if pm_f.exists() else {}
        check(pm.get("NSPrivacyTracking") is False, "PrivacyInfo.xcprivacy in the app root, NSPrivacyTracking false")
        check({"NSPrivacyAccessedAPIType": "NSPrivacyAccessedAPICategoryUserDefaults",
               "NSPrivacyAccessedAPITypeReasons": ["CA92.1"]} in pm.get("NSPrivacyAccessedAPITypes", []),
              "privacy manifest declares UserDefaults CA92.1")

        # Binary
        data = (app / exe_name).read_bytes()
        try:
            platform, minos, sdk = build_version(data)
            check(True, "executable is thin arm64")
            check(platform == 2, "LC_BUILD_VERSION platform iOS")
            check(vstr(minos) == info.get("MinimumOSVersion"), f"minos {vstr(minos)} = MinimumOSVersion "
                                                               f"{info.get('MinimumOSVersion')}")
            check(vstr(sdk) == expected["DTPlatformVersion"], f"LC_BUILD_VERSION sdk {vstr(sdk)} = "
                                                               f"{expected['DTPlatformVersion']} (ITMS-90725)")
        except (ValueError, KeyError) as e:
            check(False, f"executable: {e}")
            data = b""

        # Profile
        prof_f = app / "embedded.mobileprovision"
        prof = ota.profile_plist(prof_f.read_bytes()) if prof_f.exists() else {}
        pents = prof.get("Entitlements", {})
        check(bool(prof) and "ProvisionedDevices" not in prof and not prof.get("ProvisionsAllDevices")
              and pents.get("get-task-allow") is False, "embedded.mobileprovision is an App Store profile")
        team = (prof.get("TeamIdentifier") or ["?"])[0]
        check(pents.get("application-identifier") == f"{team}.{BUNDLE_ID}", f"profile app id {team}.{BUNDLE_ID}")
        check(bool(prof) and ota.expires_in_days(prof["ExpirationDate"]) > 0, "profile not expired")

        # Signature
        r = subprocess.run(["rcodesign", "verify", str(app / exe_name)], capture_output=True, text=True)
        check(r.returncode == 0, "rcodesign verify" + ("" if r.returncode == 0 else f": {r.stderr.strip()[-300:]}"))
        blobs = signature_blobs(data) if data else {}
        sig_ents = plistlib.loads(blobs[0xFADE7171][0][8:]) if 0xFADE7171 in blobs else None
        check(sig_ents is not None and sig_ents.get("get-task-allow") is False, "signed get-task-allow is false")
        check(sig_ents is not None and all(pents.get(k) == v for k, v in sig_ents.items()),
              "signed entitlements are granted by the profile")
        cms = b"".join(blobs.get(0xFADE0B01, []))
        check(any(c in cms for c in prof.get("DeveloperCertificates", [])), "signer is a certificate in the profile")
        cds = blobs.get(0xFADE0C02, [])
        check(bool(cds), "code directory present")
        res = (app / "_CodeSignature/CodeResources").read_bytes() if (app / "_CodeSignature/CodeResources").exists() else b""
        plist_bytes = (app / "Info.plist").read_bytes()
        check(all(slot_matches(cd, 1, plist_bytes) for cd in cds), "Info.plist matches its sealed hash")
        check(all(slot_matches(cd, 3, res) for cd in cds), "_CodeSignature/CodeResources matches its sealed hash")
        sealed = plistlib.loads(res).get("files2", {}) if res else {}
        unsealed = []
        for p in app.rglob("*"):
            rel = p.relative_to(app).as_posix()
            if not p.is_file() or rel.startswith("_CodeSignature/") or rel in (exe_name, "Info.plist"):
                continue
            e = sealed.get(rel)
            if (e.get("hash2") if isinstance(e, dict) else e) != hashlib.sha256(p.read_bytes()).digest():
                unsealed.append(rel)
        check(not unsealed, "every resource is sealed with a matching hash" + (f": {unsealed}" if unsealed else ""))
    print(f"{'ALL CHECKS PASSED' if not fails else f'{len(fails)} CHECK(S) FAILED'} (offline only: Apple's "
          "processing is the real test)")
    return len(fails)


def upload(a):
    ipa = newest_ipa(a.ipa)
    if validate(argparse.Namespace(ipa=ipa)):
        sys.exit("not uploading: fix the failed checks first")
    with zipfile.ZipFile(ipa) as z:
        info = plistlib.loads(z.read(next(n for n in z.namelist() if n.count("/") == 2
                                         and n.endswith(".app/Info.plist"))))
    apps = ota.api("GET", f"/apps?filter[bundleId]={BUNDLE_ID}&fields[apps]=bundleId")["data"]
    apps = [x for x in apps if x["attributes"]["bundleId"] == BUNDLE_ID]
    if not apps:
        sys.exit(f"no App Store Connect app record for {BUNDLE_ID} yet. Create it once in the web UI "
                 "(App Store Connect > Apps > + > New App, bundle id com.saiteja.webcamlink); the API cannot. "
                 "Then rerun upload.")
    app_id = apps[0]["id"]
    ver, bn = info["CFBundleShortVersionString"], info["CFBundleVersion"]
    up = ota.api("POST", "/buildUploads", {"data": {
        "type": "buildUploads",
        "attributes": {"cfBundleShortVersionString": ver, "cfBundleVersion": bn, "platform": "IOS"},
        "relationships": {"app": {"data": {"type": "apps", "id": app_id}}}}})["data"]["id"]
    data = ipa.read_bytes()
    f = ota.api("POST", "/buildUploadFiles", {"data": {
        "type": "buildUploadFiles",
        "attributes": {"assetType": "ASSET", "fileName": ipa.name, "fileSize": len(data), "uti": "com.apple.ipa"},
        "relationships": {"buildUpload": {"data": {"type": "buildUploads", "id": up}}}}})["data"]
    ops = f["attributes"]["uploadOperations"]
    for op in ops:  # presigned URLs: no Authorization header
        req = urllib.request.Request(op["url"], data=data[op["offset"]:op["offset"] + op["length"]],
                                     method=op["method"],
                                     headers={h["name"]: h["value"] for h in op.get("requestHeaders") or []})
        with urllib.request.urlopen(req, timeout=600) as r:
            r.read()
    print(f"uploaded {len(data)} bytes in {len(ops)} part(s)")
    ota.api("PATCH", f"/buildUploadFiles/{f['id']}", {"data": {
        "type": "buildUploadFiles", "id": f["id"],
        "attributes": {"uploaded": True, "sourceFileChecksums": {
            "file": {"hash": hashlib.md5(data).hexdigest(), "algorithm": "MD5"}}}}})

    state = {}
    for _ in range(120):  # up to an hour
        state = ota.api("GET", f"/buildUploads/{up}")["data"]["attributes"]["state"]
        if state.get("state") in ("COMPLETE", "FAILED"):
            break
        time.sleep(30)
    print(f"buildUpload {up}: {state.get('state')}")
    for kind in ("errors", "warnings", "infos"):
        for item in state.get(kind) or []:
            print(f"  {kind[:-1]} {item.get('code')}: {item.get('description')}")
    if state.get("state") != "COMPLETE":
        sys.exit(1)

    q = f"/builds?filter[app]={app_id}&filter[version]={bn}&filter[preReleaseVersion.version]={ver}" \
        "&fields[builds]=version,processingState"
    for _ in range(120):
        builds = ota.api("GET", q)["data"]
        st = builds[0]["attributes"]["processingState"] if builds else "NOT_LISTED_YET"
        if st in ("VALID", "INVALID", "FAILED"):
            break
        time.sleep(30)
    print(f"build {ver} ({bn}): {st}")
    if st != "VALID":
        sys.exit(1 if st in ("INVALID", "FAILED") else "still processing; check App Store Connect > TestFlight")


def main():
    p = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    sub = p.add_subparsers(dest="cmd", required=True)
    b = sub.add_parser("build")
    b.add_argument("--build-number", type=int, required=True, help=f"CFBundleVersion, {MIN_BUILD}+, always increasing")
    for name in ("validate", "upload"):
        sub.add_parser(name).add_argument("ipa", nargs="?")
    a = p.parse_args()
    os.umask(0o077)
    if a.cmd == "build":
        build(a)
    elif a.cmd == "validate":
        sys.exit(1 if validate(a) else 0)
    else:
        upload(a)


if __name__ == "__main__":
    main()
