"""Pull the latest (or a named) FieldDebug diagnostic bundle from Quest 3 over USB/Wi-Fi ADB.

Usage:
  python Tools/pull_debug_report.py                # one online device
  python Tools/pull_debug_report.py --serial "<quest-serial>"
  python Tools/pull_debug_report.py --serial "<quest-lan-ip>:5555" --list
"""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys

from field_debug_report import build_report
from verify_xr_apk import PACKAGE

REMOTE_ROOT = f"/sdcard/Android/data/{PACKAGE}/files/FieldDebug"


def default_adb():
    found = shutil.which("adb")
    if found:
        return found
    for env_key in ("ANDROID_SDK_ROOT", "ANDROID_HOME"):
        sdk = os.environ.get(env_key)
        if sdk:
            candidate = Path(sdk) / "platform-tools" / ("adb.exe" if os.name == "nt" else "adb")
            if candidate.is_file():
                return str(candidate)
    local_candidate = Path(__file__).resolve().parents[3] / ".toolchain" / "android-sdk" / "platform-tools" / ("adb.exe" if os.name == "nt" else "adb")
    if local_candidate.is_file():
        return str(local_candidate)
    return "adb"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", default=default_adb())
    parser.add_argument("--serial", default=os.environ.get("ABPLAYER_QUEST_SERIAL"),
                        help="USB serial or <quest-lan-ip>:5555 (default: ABPLAYER_QUEST_SERIAL or the only online device)")
    parser.add_argument("--session", default="", help="Specific session folder name; defaults to latest")
    parser.add_argument("--out", type=Path, default=Path("Build/FieldDebugReports"), help="Local output folder")
    parser.add_argument("--list", action="store_true", help="List available sessions on headset without pulling")
    args = parser.parse_args()

    if not args.serial:
        try:
            listing = subprocess.run([args.adb, "devices"], capture_output=True, text=True, check=True)
        except (OSError, subprocess.CalledProcessError) as exc:
            parser.exit(1, f"Could not list ADB devices: {getattr(exc, 'stderr', None) or exc}\n")
        online = [fields[0] for line in listing.stdout.splitlines()
                  if len(fields := line.split()) >= 2 and fields[1] == "device"]
        if len(online) != 1:
            parser.error(f"found {len(online)} online ADB devices; specify --serial")
        args.serial = online[0]
    elif ":" in args.serial:
        subprocess.run([args.adb, "connect", args.serial], check=False)

    adb = [args.adb, "-s", args.serial]
    res = subprocess.run([*adb, "shell", f"ls -1 {REMOTE_ROOT} 2>/dev/null"], capture_output=True, text=True)
    sessions = sorted(line.strip() for line in res.stdout.splitlines() if line.strip())
    if not sessions:
        print(f"No FieldDebug sessions found under {REMOTE_ROOT}")
        return 1

    if args.list:
        for s in sessions:
            print(s)
        return 0

    target = args.session or sessions[-1]
    if target not in sessions:
        print(f"Session '{target}' not found. Available: {', '.join(sessions)}")
        return 1

    args.out.mkdir(parents=True, exist_ok=True)
    dest = args.out / target
    subprocess.run([*adb, "pull", f"{REMOTE_ROOT}/{target}", str(args.out)], check=True)
    print(f"Pulled FieldDebug bundle -> {dest.resolve()}")
    summary = dest / "summary.txt"
    if summary.exists():
        print("\n" + summary.read_text(encoding="utf-8", errors="replace"))
    report = build_report(dest)
    print(f"Synced HTML report -> {report['reportPath']} (vrapi={report['vrapiSamples']}s, episodes={report['episodesCount']})")
    for row in report["breakdown"]:
        print(
            f"  {row['segment']:28s} {row['seconds']:3d}s | FPS {row['avg_fps']:4.1f} (min {row['min_fps']:2d}) | "
            f"Stale {row['stale_per_s']:4.1f}/s (max {row['stale_max']:2d}) | App {row['avg_app_ms']:5.2f}ms | "
            f"GPU {row['avg_gpu_pct']:4.1f}%@{row['avg_gpu_mhz']} | CPU {row['avg_cpu_pct']:4.1f}%"
        )
    return 0


if __name__ == "__main__":
    sys.exit(main())
