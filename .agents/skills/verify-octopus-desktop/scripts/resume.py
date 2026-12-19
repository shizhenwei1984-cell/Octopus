"""Read a cohort without launching anything. Report next side or export the complete ledger."""
import argparse
import json
from pathlib import Path
import subprocess

from audit import load, require, footprint, key_latency, switch_latency, verify_resume, p95
from build import digest, manifest
from preflight import pinned
from plan import environment


def status(root, tools):
    check = subprocess.run(["node", tools/"perf-check.mjs", root/"plan.json"],
                           check=True, capture_output=True, text=True)
    plan = load(root/"plan.json")
    ready = load(root/"ready.json")
    require(json.loads(check.stdout) == ready, "preflight mismatch")
    require(ready["verdict"] == "ready" and ready["planSha256"] == digest(root/"plan.json"), "changed plan")
    require(plan["mode"] == "comparison" and not plan["guards"], "use one measured path per cohort")
    require(plan["direction"] == "lower", "desktop metrics are lower-is-better")
    modes = set()
    for side in "AB":
        folder = root/side
        modes.add(pinned(folder, plan[side]["sha256"])[0])
        require(load(folder/"build.json")["revision"] == plan[side]["revision"], "wrong revision")
    require(len(modes) == 1, "different harness modes")
    mode = modes.pop()
    fast = plan["environment"]["workload"] == "a7-peak-5ms"
    require(plan["environment"]["workload"] == ("a7-peak-5ms" if mode == "a7" and fast else mode),
            "unexpected workload")
    require(plan["environment"] == environment(mode, plan["environment"]["workload"]), "host or kit changed")
    require(not fast or plan["surface"] == "proxy", "accelerated runs are diagnostic")
    require(plan["unit"] == ("MB" if mode == "a7" else "ms"), "unit mismatch")
    require((tools/"perf-check.mjs").is_file(), "checker not installed")
    ledger, pooled = [], {"A": [], "B": []}
    fixture_pin = None
    count = plan["count"]
    cap = plan["maxAttempts"]
    first = plan["first"]
    valid = 0
    for index in range(1, cap+1):
        if valid == count:
            break
        _, order = verify_resume(ledger, count, cap, first)
        attempt = root/"runs"/str(index)
        notice = attempt/"interruption.json"
        if notice.exists():
            incident = load(notice)
            proof = attempt/"evidence.txt"
            require(incident["kind"] in ("lock", "confirmed-external") and proof.read_text().strip()
                    and incident["sha256"] == digest(proof) and any((attempt/s).exists() for s in order),
                    "missing incident evidence")
            ledger.append(dict(attempt=index, interruption=incident["kind"], evidence=str(proof.relative_to(root))))
            continue
        runs = []
        for side in order:
            folder = attempt/side
            if not folder.exists():
                require(not any(int(f.name)>index for f in (root/"runs").glob("*") if f.is_dir())
                        and (runs or not (attempt/order[1]).exists()), "missing earlier run")
                return dict(state="next", attempt=index, order=order, side=side, completed=valid,
                            sha256=plan[side]["sha256"], output=str(folder))
            require(not (folder/"failure.json").exists(), "failure needs review")
            meta = load(folder/"result.json")
            require((meta["mode"], meta["side"], meta["attempt"], meta["build"], meta["accelerated"]) ==
                    (mode, side, index, plan[side]["sha256"], fast), "receipt mismatch")
            require(meta["runner"] == digest(Path(__file__).with_name("measure.py"))
                    and meta["environment"] == plan["environment"]
                    and meta["raw"] == digest(folder/"data.json"), "runner or raw data changed")
            fixtures = manifest(folder/"fixtures")
            require(fixtures and meta["fixtures"] == fixtures and fixture_pin in (None, fixtures), "fixture mismatch")
            fixture_pin = fixtures
            d = load(folder/"data.json")
            if mode == "a7":
                require(d["arm"] == side and d["intervalMs"] == (5 if fast else 50)
                        and meta["timeline"] == digest(folder/"samples.jsonl")
                        and meta["summary"] == digest(folder/"summary.json"), "A7 identity or timeline")
                measured = footprint(folder)
            else:
                require(d["runId"] == index and d["side"] == ("baseline" if side == "A" else "candidate"),
                        "replayed wrong run")
                measured = (key_latency if mode == "a8" else switch_latency)(d)
                if mode == "a8":
                    pooled[side].extend(measured["pixels"])
            require(all(meta[k] == v for k,v in measured.items()) and measured["samples"] >= plan["minSamples"],
                    "wrong measurement")
            runs.append(dict(id=str(folder.relative_to(root)), side=side, **plan[side],
                             **{k:plan[k] for k in ("metric", "environment", "unit", "surface")},
                             samples=measured["samples"], value=measured["value"], guards={}, errors=0))
        ledger.append(dict(attempt=index, runs=runs))
        valid += 1
    require(valid == count, "attempt cap reached")
    require(not any(int(f.name)>len(ledger) for f in (root/"runs").iterdir() if f.is_dir()), "unexpected attempts")
    return dict(state="complete", attempts=ledger, pooledP95ms={s: p95(v) for s,v in pooled.items() if v})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("--tools", type=Path, default=Path.home()/".agents/skills/octopus-poteto-mode/scripts")
    args = parser.parse_args()
    print(json.dumps(status(args.root.resolve(), args.tools), indent=2))
