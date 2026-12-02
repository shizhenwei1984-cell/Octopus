#!/usr/bin/env python3
"""Scoped compatibility check for the pinned SQLitePCLRaw native assets.

Inspects bytes already restored in the local NuGet cache; it does not execute the native
libraries, contact the network, or reproduce the vulnerability.
"""

import argparse
import re
import sys
import zipfile
from pathlib import Path

MIN_SQLITE = (3, 50, 2)
MAX_GLIBC = (2, 28)
VERSION = "2.1.14"

DESKTOP = {
    "linux-x64": ("libe_sqlite3.so", True),
    "linux-arm64": ("libe_sqlite3.so", True),
    "linux-musl-x64": ("libe_sqlite3.so", False),
    "osx-x64": ("libe_sqlite3.dylib", False),
    "osx-arm64": ("libe_sqlite3.dylib", False),
    "win-x64": ("e_sqlite3.dll", False),
}


def versions(data: bytes, pattern: bytes):
    found = set()
    for match in re.findall(pattern, data):
        try:
            found.add(tuple(int(part) for part in match.decode("ascii").split(".")))
        except (ValueError, UnicodeDecodeError):
            pass
    return sorted(found)


def sqlite_versions(data: bytes):
    return versions(data, rb"(3\.[0-9]+\.[0-9]+)")


def check_blob(label: str, data: bytes, glibc_bound: bool, errors: list[str]) -> None:
    sqlites = sqlite_versions(data)
    if not sqlites:
        errors.append(f"{label}: no SQLite version string found")
    elif max(sqlites) < MIN_SQLITE:
        errors.append(f"{label}: SQLite {max(sqlites)} is older than {MIN_SQLITE}")
    else:
        sqlite = max(sqlites)
        print(f"{label}: SQLite {sqlite[0]}.{sqlite[1]}.{sqlite[2]}")

    glibcs = versions(data, rb"GLIBC_([0-9]+(?:\.[0-9]+)+)")
    # GLIBC_2.2.5 has two numeric components; normalize all to two for the support bound.
    normalized = sorted({item[:2] for item in glibcs})
    if glibc_bound:
        if b"libc.so.6" not in data:
            errors.append(f"{label}: linux-gnu asset does not reference libc.so.6")
        if not normalized:
            errors.append(f"{label}: no GLIBC symbol versions found")
        elif max(normalized) > MAX_GLIBC:
            errors.append(f"{label}: requires GLIBC {max(normalized)} above {MAX_GLIBC}")
        else:
            glibc = max(normalized)
            print(f"{label}: maximum GLIBC requirement {glibc[0]}.{glibc[1]}")
    elif normalized and label.startswith("linux-musl"):
        errors.append(f"{label}: musl asset unexpectedly references GLIBC versions {normalized}")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--packages", type=Path, default=Path.home() / ".nuget/packages")
    parser.add_argument("--android-aar", type=Path, help="optional Android AAR path when the mobile target has not been restored")
    args = parser.parse_args()
    root = args.packages / "sqlitepclraw.lib.e_sqlite3" / VERSION
    errors: list[str] = []
    if not root.exists():
        print(f"error: restored package not found: {root}", file=sys.stderr)
        return 1

    for rid, (name, glibc_bound) in DESKTOP.items():
        path = root / "runtimes" / rid / "native" / name
        if not path.exists():
            errors.append(f"missing desktop asset: {path}")
            continue
        check_blob(f"desktop/{rid}", path.read_bytes(), glibc_bound, errors)

    android = args.android_aar or args.packages / "sqlitepclraw.lib.e_sqlite3.android" / VERSION / "lib/net6.0-android31.0/SQLitePCLRaw.lib.e_sqlite3.android.aar"
    if android.exists():
        with zipfile.ZipFile(android) as aar:
            for name in sorted(n for n in aar.namelist() if n.startswith("jni/") and n.endswith(".so")):
                check_blob(f"android/{name}", aar.read(name), False, errors)
    else:
        print(f"android assets not restored locally; skipped optional AAR inspection ({android})")

    if errors:
        for error in errors:
            print(f"error: {error}", file=sys.stderr)
        return 1
    print(f"SQLitePCLRaw {VERSION} native asset compatibility checks passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
