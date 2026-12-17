#!/usr/bin/env python3
"""Set Webcam Link's App Store listing through the App Store Connect API (re-runnable).

Sets the version (0.2.1, copyright, attached build), listing text, subtitle, categories, a free price and the
6.9-inch iPhone screenshots. Left to the App Store Connect website: App Privacy, age rating, availability, review
contact, EU trader status; support/privacy URLs once the GitHub Pages site is live (pass --urls).

  python3 appstore_meta.py --build 7 --shots /mnt/c/.../appstore-1.png ... [--urls]
"""
import argparse
import hashlib
import sys
import urllib.request
from pathlib import Path

sys.path.insert(0, "/mnt/d/Home-lab/ios-app-wt/ota/scripts")
import ota  # noqa: E402

APP = "6848379847"
VERSION = "0.2.1"
SITE = "https://saiteja007-mv.github.io/webcam-link"
SUBTITLE = "Your phone as a PC webcam"
PROMO = ("Free, no ads, no account. Use your iPhone camera and mic in every Windows app over USB or Wi-Fi. "
         "Needs the free Webcam Link app on Windows 11.")
KEYWORDS = "webcam,camera,microphone,mic,usb,wifi,streaming,virtual camera,pc,windows,video call,live,record,4k"
DESCRIPTION = """Webcam Link turns your iPhone into a sharp, low-latency webcam and microphone for your Windows PC.

IMPORTANT: Webcam Link needs the free Webcam Link app on a Windows 11 PC. Install that first (link on our website), then pair your phone once.

HOW IT WORKS
1. Open Webcam Link on your iPhone and on your PC.
2. Connect with a USB cable or the same Wi-Fi.
3. Check that both screens show the same 6-digit code and tap Pair. You only do this once.
4. In OBS, Zoom, Microsoft Teams, Google Meet, Discord or your browser, choose "Webcam Link" as the camera.

WHAT YOU GET
- Up to 4K video from your iPhone camera
- Switch between ultra-wide, wide, telephoto and front camera
- Manual focus, exposure, ISO, shutter speed and white balance, from the phone or from the PC
- Torch
- Background blur on the phone, so every app gets it
- Record a clean copy on the phone and save it to Photos (optional)
- Your iPhone microphone as a Windows microphone
- Works over USB (lowest delay, phone keeps charging) or Wi-Fi, and switches automatically
- Pair up to four phones; each shows up as its own camera
- Quality steps down by itself when the phone gets hot
- Screen dims while streaming to save battery

PRIVATE BY DESIGN
- No account, no ads, no analytics, no servers
- Video and audio go only to your own PC, on your own network or cable, and are end-to-end encrypted after pairing
- Free and open source

GOOD TO KNOW
- Keep the app open while streaming. iOS stops the camera when an app goes to the background.
- For the microphone on Windows, the PC app uses the free VB-CABLE virtual audio device (the installer helps you set it up).
- For USB, Windows needs Apple's "Apple Devices" app (Microsoft Store) or iTunes.

Needs iOS 26 or later."""


def one(path, pred=lambda x: True, what="item"):
    hits = [x for x in ota.api("GET", path)["data"] if pred(x)]
    if not hits:
        sys.exit(f"no {what} at {path}")
    return hits[0]


def patch(kind, id_, attrs=None, rels=None):
    data = {"type": kind, "id": id_}
    if attrs:
        data["attributes"] = attrs
    if rels:
        data["relationships"] = rels
    ota.api("PATCH", f"/{kind}/{id_}", {"data": data})


def upload_screenshots(loc_id, files):
    sets = ota.api("GET", f"/appStoreVersionLocalizations/{loc_id}/appScreenshotSets")["data"]
    s = next((x for x in sets if x["attributes"]["screenshotDisplayType"] == "APP_IPHONE_67"), None)
    if s is None:
        s = ota.api("POST", "/appScreenshotSets", {"data": {
            "type": "appScreenshotSets", "attributes": {"screenshotDisplayType": "APP_IPHONE_67"},
            "relationships": {"appStoreVersionLocalization": {"data": {"type": "appStoreVersionLocalizations",
                                                                          "id": loc_id}}}}})["data"]
    if ota.api("GET", f"/appScreenshotSets/{s['id']}/appScreenshots")["data"]:
        print("screenshots already uploaded, skipping")  # ponytail: delete them in the website to replace
        return
    for f in map(Path, files):
        blob = f.read_bytes()
        shot = ota.api("POST", "/appScreenshots", {"data": {
            "type": "appScreenshots", "attributes": {"fileName": f.name, "fileSize": len(blob)},
            "relationships": {"appScreenshotSet": {"data": {"type": "appScreenshotSets", "id": s["id"]}}}}})["data"]
        for op in shot["attributes"]["uploadOperations"]:
            part = blob[op["offset"]:op["offset"] + op["length"]]
            req = urllib.request.Request(op["url"], data=part, method=op["method"],
                                         headers={h["name"]: h["value"] for h in op["requestHeaders"]})
            urllib.request.urlopen(req, timeout=120).read()
        patch("appScreenshots", shot["id"], {"uploaded": True, "sourceFileChecksum": hashlib.md5(blob).hexdigest()})
        print(f"screenshot {f.name} uploaded")


def free_price():
    try:  # a new app has no schedule yet: 404
        if ota.api("GET", f"/apps/{APP}/appPriceSchedule?include=manualPrices").get("included"):
            print("price already set")
            return
    except SystemExit as e:
        if "HTTP 404" not in str(e):
            raise
    pts = ota.api("GET", f"/apps/{APP}/appPricePoints?filter[territory]=USA&limit=200")["data"]
    free = next(p for p in pts if float(p["attributes"]["customerPrice"]) == 0)
    ota.api("POST", "/appPriceSchedules", {
        "data": {"type": "appPriceSchedules", "relationships": {
            "app": {"data": {"type": "apps", "id": APP}},
            "baseTerritory": {"data": {"type": "territories", "id": "USA"}},
            "manualPrices": {"data": [{"type": "appPrices", "id": "${free}"}]}}},
        "included": [{"type": "appPrices", "id": "${free}", "attributes": {"startDate": None},
                      "relationships": {"appPricePoint": {"data": {"type": "appPricePoints", "id": free["id"]}}}}]})
    print("price: free")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--build", type=int, required=True, help="build number (CFBundleVersion) to attach")
    p.add_argument("--shots", nargs="*", default=[], help="1320x2868 PNGs, in listing order")
    p.add_argument("--urls", action="store_true", help="also set support/marketing/privacy URLs (site must be live)")
    a = p.parse_args()

    ver = one(f"/apps/{APP}/appStoreVersions?filter[platform]=IOS",
              lambda v: v["attributes"]["appStoreState"] in ("PREPARE_FOR_SUBMISSION", "DEVELOPER_REJECTED"),
              "editable version")
    patch("appStoreVersions", ver["id"], {"versionString": VERSION, "copyright": "2026 Saiteja Mothukuri"})
    build = one(f"/builds?filter[app]={APP}&filter[version]={a.build}&filter[preReleaseVersion.version]={VERSION}",
                what=f"build {VERSION} ({a.build})")
    ota.api("PATCH", f"/appStoreVersions/{ver['id']}/relationships/build", {"data": {"type": "builds",
                                                                                     "id": build["id"]}})
    print(f"version {VERSION}, build {a.build} attached")

    loc = one(f"/appStoreVersions/{ver['id']}/appStoreVersionLocalizations",
              lambda x: x["attributes"]["locale"] == "en-US", "en-US version localization")
    attrs = {"description": DESCRIPTION, "keywords": KEYWORDS, "promotionalText": PROMO}
    if a.urls:
        attrs |= {"supportUrl": f"{SITE}/support/", "marketingUrl": f"{SITE}/"}
    patch("appStoreVersionLocalizations", loc["id"], attrs)
    print("description, keywords, promo text set" + (", support/marketing URLs set" if a.urls else ""))

    info = one(f"/apps/{APP}/appInfos", lambda x: x["attributes"].get("appStoreState") != "READY_FOR_SALE",
               "editable app info")
    patch("appInfos", info["id"], rels={
        "primaryCategory": {"data": {"type": "appCategories", "id": "PHOTO_AND_VIDEO"}},
        "secondaryCategory": {"data": {"type": "appCategories", "id": "UTILITIES"}}})
    iloc = one(f"/appInfos/{info['id']}/appInfoLocalizations", lambda x: x["attributes"]["locale"] == "en-US",
               "en-US app info localization")
    patch("appInfoLocalizations", iloc["id"], {"subtitle": SUBTITLE} |
          ({"privacyPolicyUrl": f"{SITE}/privacy/"} if a.urls else {}))
    print("subtitle, categories set" + (", privacy URL set" if a.urls else ""))

    free_price()
    if a.shots:
        upload_screenshots(loc["id"], a.shots)


if __name__ == "__main__":
    main()
