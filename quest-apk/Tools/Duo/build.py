"""Build a side-by-side Quest launcher with the pinned ABPlayer runtime."""
import hashlib
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import ZIP_STORED, ZipFile

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import verify_xr_apk as xr

OFFICIAL = "9d230567ecb09bf8d0bcbaafba988b35ebe2cc7629122d91c74495a40a7661d7"
APP = "net.xuqiangzhang.abduo"
HOME = APP + ".DuoHomeActivity"
VR = "com.abplayer.xr.AbPlayerActivity"
PANEL = "com.abplayer.xr.DouyinPanelActivity"
A = xr.ANDROID
NAME = A + "name"
check = xr.require


def manifest(z):
    return xr.manifest_tree(z.read("AndroidManifest.xml"))


def prepare(z):
    ET.register_namespace("android", A[1:-1])
    ET.register_namespace("horizonos", "http://schemas.horizonos/sdk")
    original = manifest(z)
    root = ET.parse(HERE / "AndroidManifest.xml").getroot()
    app = root.find("application")
    for el in original:
        if el.tag in ("uses-permission", "uses-feature", "supports-screens"):
            root.insert(list(root).index(app), el)
    for el in original.find("application"):
        if el.tag in ("uses-native-library", "meta-data") and el.get(NAME) != "com.oculus.telemetry.project_guid":
            app.append(el)
    unity = ET.parse(HERE.parents[1] / "Assets/Plugins/Android/LauncherManifest.xml")
    app.append(next(el for el in unity.findall("application/activity") if el.get(NAME) == PANEL))
    ET.indent(root)
    ET.ElementTree(root).write("AndroidManifest.xml", encoding="utf-8", xml_declaration=True)


def payload(z):
    for entry in z.infolist():
        name = entry.filename
        if (name == "classes.dex" or name.endswith(".version")
                or name.startswith(("assets/", "lib/", "res/", "kotlin/", "okhttp3/"))):
            yield entry


def resources(z):
    # Unity looks up string/game_view_content_description using the Android
    # package name. Keep every resource ID, but declare this app as the owner.
    data = bytearray(z.read("resources.arsc"))
    check(data[:4] == b"\x02\x00\x0c\x00" and xr.u32(data, 8) == 1, "resource table")
    packages = [p for kind, header, p in xr.chunks(data, 12, len(data))
                if kind == 0x0200 and header == 288 and xr.u32(p, 8) == 0x7f]
    check(len(packages) == 1, "resource package")
    field = packages[0][12:268]
    check(bytes(field).decode("utf-16le").rstrip("\0") == "com.abplayer.vr", "resource owner")
    field[:] = APP.encode("utf-16le").ljust(256, b"\0")
    return data


def assemble(z):
    with ZipFile("layout.apk") as layout, ZipFile("unsigned.apk", "x", compresslevel=2) as out:
        out.writestr("AndroidManifest.xml", layout.read("AndroidManifest.xml"))
        out.writestr("classes2.dex", Path("dex/classes.dex").read_bytes())
        out.writestr("resources.arsc", resources(z))
        for item in payload(z):
            out.writestr(item.filename, z.read(item), compress_type=item.compress_type)


def verify(z):
    with ZipFile("duo.apk") as out:
        check(out.testzip() is None and len(set(out.namelist())) == len(out.namelist()), "zip integrity")
        root, old = manifest(out), manifest(z)
        check(root.get("package") == APP, "package")
        permissions = lambda r: {e.get(NAME) for e in r.findall("uses-permission")}
        check(permissions(root) == permissions(old), "permissions")
        app = root.find("application")
        for attr in ("icon", "roundIcon", "banner", "networkSecurityConfig"):
            check(app.get(A+attr) == old.find("application").get(A+attr), attr)
        activities = {e.get(NAME): e for e in app.findall("activity")}
        check(set(activities) == {HOME, PANEL, VR}, "activities")
        check(activities[VR].get(A+"theme") == old.find("application/activity").get(A+"theme"), "theme")
        for name, e in activities.items():
            cats = {c.get(NAME) for c in e.findall("intent-filter/category")}
            check(("android.intent.category.LAUNCHER" in cats) == (name == HOME), "launcher")
            check(e.get(A+"exported") == str(name == HOME).lower(), "exported")
            check("com.oculus.intent.category." + ("VR" if name == VR else "2D") in cats, name)
        code = set(xr.dex_classes(out.read("classes.dex")))
        extra = set(xr.dex_classes(out.read("classes2.dex")))
        check(not code & extra and {HOME, PANEL, "com.abplayer.xr.DouyinRoutes"} <= extra, "new code")
        check({"com.abplayer.xr."+c for c in xr.CORE} <= code, "player classes")
        check(out.read("classes2.dex") == Path("dex/classes.dex").read_bytes(), "new dex")
        check(out.getinfo("resources.arsc").compress_type == ZIP_STORED, "resources")
        check(out.read("resources.arsc") == resources(z), "resource identity")
        count = 0
        for item in payload(z):
            check(out.getinfo(item.filename).compress_type == item.compress_type and
                  out.read(item.filename) == z.read(item), item.filename)
            count += 1
        print(f"PASS: {count} original runtime files identical, {len(code)} original classes, "
              f"{len(extra)} new classes. Launcher, VR, web panel, resources and permissions verified.")


if __name__ == "__main__":
    _, mode, apk = sys.argv
    with open(apk, "rb") as f:
        check(hashlib.file_digest(f, "sha256").hexdigest() == OFFICIAL, "unexpected official APK")
    with ZipFile(apk) as original:
        {"prepare": prepare, "assemble": assemble, "verify": verify}[mode](original)
