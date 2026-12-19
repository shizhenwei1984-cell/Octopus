"""Build a dedicated desktop probe from one committed tree without modifying its ordinary outputs."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import plistlib
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
FLAGS = dict(DOTNET_GENERATE_ASPNET_CERTIFICATE="false", DOTNET_CLI_TELEMETRY_OPTOUT="1",
             DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_NOLOGO="1")


def digest(path):
    h = hashlib.sha256()
    with path.open("rb") as file:
        for chunk in iter(lambda: file.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def manifest(folder):
    return {str(f.relative_to(folder)): digest(f) for f in sorted(folder.rglob("*")) if f.is_file()}


def build(repo, mode, out):
    if (platform.system(), platform.machine()) != ("Darwin", "arm64"):
        raise SystemExit("Native probes require Apple silicon macOS")
    def git(*args):
        return subprocess.check_output(["git", "-C", repo, *args], text=True).strip()
    if git("status", "--porcelain", "--untracked-files=normal"):
        raise SystemExit("Select a clean checkout with a committed candidate")
    rev = git("rev-parse", "HEAD")
    out.mkdir(parents=True, exist_ok=False)
    kit = ROOT / "native" / mode
    aot = mode == "a7"
    dst = out / ("Probe.app/Contents/MacOS" if aot else "host")
    dst.mkdir(parents=True)
    with tempfile.TemporaryDirectory(dir=out) as temp:
        archive = out / "source.tar"
        git("archive", "--output", str(archive), rev)
        subprocess.run(["tar", "-xf", archive, "-C", temp], check=True)
        archive.unlink()
        args = ["publish", "src/Octopus.App", "-r", "osx-arm64"] if aot else ["build", "tests/Octopus.App.Tests"]
        targets = kit / ("aot.targets" if aot else "harness.targets")
        cmd = ["dotnet", *args, "-c", "Release", "-o", str(dst),
               "-p:CustomAfterMicrosoftCommonTargets=" + str(targets),
               "-p:RunAnalyzers=false", "-p:GenerateDocumentationFile=false"]
        with (out / "build.log").open("w") as log:
            subprocess.run(cmd, env={**os.environ, **FLAGS}, cwd=temp, stdout=log, stderr=subprocess.STDOUT, check=True)
    libs = "Cocoa CoreGraphics CoreMedia CoreVideo ImageIO Metal QuartzCore ScreenCaptureKit UniformTypeIdentifiers"
    subprocess.run(["clang", "-O2", "-fobjc-arc", "-dynamiclib", str(kit / "native_mac_e2e.m"),
                    *(arg for lib in libs.split() for arg in ("-framework", lib)),
                    "-o", str(dst / "libnative_mac_e2e.dylib")], check=True)
    if aot:
        subprocess.run(["clang", "-O2", "-dynamiclib", str(kit / "sample.c"), "-o", str(dst / "libsample.dylib")], check=True)
        (dst.parent / "Info.plist").write_bytes(plistlib.dumps(dict(
            CFBundleExecutable="Octopus", CFBundleIdentifier="si.octoterm.test.desktop",
            CFBundleName="OctopusProbe", CFBundlePackageType="APPL", NSHighResolutionCapable=True,
            LSMinimumSystemVersion="13.0")))
    payload = out / ("Probe.app" if aot else "host")
    info = dict(mode=mode, revision=rev, command=cmd, sources=manifest(kit), files=manifest(payload))
    pin = out / "build.json"
    pin.write_text(json.dumps(info, indent=2) + "\n")
    print(rev, mode, digest(pin))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["a7", "a8", "a11"])
    parser.add_argument("repo", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    build(args.repo.resolve(), args.mode, args.output.resolve())
