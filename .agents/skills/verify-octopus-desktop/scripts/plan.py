"""Create a comparison plan in a new cohort with builds under A and B."""
import argparse
import json
from pathlib import Path
import platform
import subprocess

from audit import load, require
from build import digest
from preflight import pinned


def environment(mode, workload):
    machine = subprocess.check_output(["/usr/sbin/sysctl", "-n", "hw.model"], text=True).strip()
    return dict(machine=machine+" macOS "+platform.mac_ver()[0], build="Release", workload=workload,
               renderer="Metal", runtime="NativeAOT" if mode=="a7" else "JIT",
               runner={name: digest(Path(__file__).with_name(name + ".py"))
                       for name in ("measure", "audit", "preflight", "lockcheck", "resume", "plan", "build")})


def prepare(root, tools, noise, accelerated, pairs, cap):
    require(not (root/"runs").exists() and not (root/"ready.json").exists(), "existing cohort")
    identities = {}
    modes = set()
    for side in "AB":
        folder = root/side
        pin = digest(folder/"build.json")
        modes.add(pinned(folder, pin)[0])
        identities[side] = dict(revision=load(folder/"build.json")["revision"], sha256=pin)
    require(len(modes)==1 and identities["A"]["revision"] != identities["B"]["revision"],
            "select two different revisions of the same probe")
    mode = modes.pop()
    require(not accelerated or mode == "a7", "only A7 supports accelerated runs")
    require(platform.system() == "Darwin" and platform.machine()=="arm64", "macOS arm64 only")
    workload = "a7-peak-5ms" if accelerated else mode
    metric, units, samples = {
        "a7": ("Process footprint P95 over 180 seconds", "MB", 720),
        "a7-peak-5ms": ("Physical peak across immediate returns", "MB", 350),
        "a8": ("Per-run key-to-composited-pixel P95", "ms", 60),
        "a11": ("Median tab click to frame after marker ready", "ms", 5),
    }[workload]
    env = environment(mode, workload)
    plan = dict(mode="comparison", metric=metric, unit=units, environment=env, **identities,
                surface="proxy" if accelerated or mode == "a8" else "end-to-end", guards={},
                count=pairs, minSamples=samples, direction="lower", first="AB",
                minWins=max(pairs//2+1, pairs-1), noise=noise, maxAttempts=cap)
    path = root/"plan.json"
    with path.open("x") as f:
        json.dump(plan, f, indent=2, allow_nan=False)
    check = subprocess.run(["node", tools/"perf-check.mjs", path], capture_output=True, text=True)
    require(check.returncode == 0, check.stdout + check.stderr)
    with (root/"ready.json").open("x") as f:
        f.write(check.stdout)
    print(check.stdout)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("--noise", type=float, required=True, help="absolute floor from measured controls")
    parser.add_argument("--pairs", type=int, default=5)
    parser.add_argument("--cap", type=int, default=8)
    parser.add_argument("--accelerated", action="store_true")
    parser.add_argument("--tools", type=Path, default=Path.home()/".agents/skills/octopus-poteto-mode/scripts")
    args = parser.parse_args()
    prepare(args.root.resolve(), args.tools, args.noise, args.accelerated, args.pairs, args.cap)
