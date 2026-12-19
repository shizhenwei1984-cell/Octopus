"""Check a pinned native payload or execute isolated ordinary Avalonia smoke tests."""
import argparse
import json
import os
from pathlib import Path
import platform
import re
import subprocess
import tempfile

from audit import load, require
from build import FLAGS, ROOT, digest, manifest
from lockcheck import state


def pinned(folder, expected):
    require(digest(folder/"build.json") == expected, "changed build manifest")
    info = load(folder/"build.json")
    mode = info["mode"]
    require(mode in ("a7", "a8", "a11"), "invalid mode")
    bundle = folder/("Probe.app" if mode == "a7" else "host")
    require(manifest(bundle) == info["files"] and manifest(ROOT/"native"/mode) == info["sources"],
            "binary or harness changed")
    return mode, bundle/"Contents/MacOS" if mode == "a7" else bundle


def unlocked():
    require(platform.system() == "Darwin" and platform.machine() == "arm64", "native host unavailable")
    require(state() == "unlocked", "locked or unknown console")
    require("PROBE_DOUBLE" not in os.environ, "unexpected renderer override")


def isolated(root):
    env = {**FLAGS, "PATH": "/usr/bin:/bin", "LANG": "en_US.UTF-8"}
    for key in ("DOTNET_ROOT", "USER", "LOGNAME", "__CF_USER_TEXT_ENCODING", "DOTNET_ROLL_FORWARD"):
        if key in os.environ:
            env[key] = os.environ[key]
    for key in ("HOME", "TMPDIR", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "OCTOPUS_DATA_DIR"):
        folder = root/key
        folder.mkdir()
        env[key] = str(folder)
    return env


def smoke(repo, output):
    exe = repo/"tests/Octopus.App.Tests/bin/Release/net11.0/Octopus.App.Tests"
    if os.name == "nt":
        exe = exe.with_suffix(".Tests.exe")
    require(exe.is_file(), "build ordinary Release test host first")
    output.mkdir(parents=True, exist_ok=False)
    for name in ("AgentGui.ComposerLayoutTests", "AgentGuiInlineSkillTests", "Settings.TerminalFontPickerTests"):
        log = output/(name+".log")
        with tempfile.TemporaryDirectory() as tmp, log.open("w") as stream:
            command = [str(exe), "-noColor", "-class", "Octopus.App.Tests."+name]
            subprocess.run(command, cwd=repo, env=isolated(Path(tmp)), timeout=150, stdout=stream,
                           stderr=subprocess.STDOUT, check=True)
        text = log.read_text()
        require(re.search(r"Total: [1-9]\d*, Errors: 0, Failed: 0, Skipped: 0, Not Run: 0,", text),
                f"missing or skipped cases in {log}")
        print(name, text.strip().splitlines()[-1])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    group = parser.add_subparsers(dest="action", required=True)
    test = group.add_parser("smoke")
    test.add_argument("repo", type=Path)
    test.add_argument("out", type=Path)
    gate = group.add_parser("native")
    gate.add_argument("build", type=Path)
    gate.add_argument("sha256")
    args = parser.parse_args()
    if args.action == "smoke":
        smoke(args.repo.resolve(), args.out.resolve())
    else:
        mode, host = pinned(args.build, args.sha256)
        unlocked()
        print(json.dumps(dict(mode=mode, host=str(host), status="ready")))
