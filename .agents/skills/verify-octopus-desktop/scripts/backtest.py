"""Replay archived experiments offline. Never launches an app or writes to an archive."""
import argparse
import json
import math
import statistics
import subprocess
from pathlib import Path

from audit import footprint, key_latency, load, p95, require, switch_latency
from build import digest

# The historical adapter owns old folder and schema names. The decision rule has no case identifiers.
def replay(root, tools, output):
    stream = root / "stream-0f39e3b7"
    prod = root / "style-6da06c21/native"
    old = root / "perf-check-reflect"
    output.mkdir(parents=True, exist_ok=False)
    results = {}

    def experiment(name, plan, ledger, signal, hypothesis, intervention, guard, raw=None, ready=None):
        spec = dict(hypothesis=hypothesis, intervention=intervention, outcome=load(plan)["metric"],
                    falsifier="observed reduction within noise or a failed guard", upperBound=None,
                    signal=signal, guard="retained work, content and interaction checks",
                    evidence=str(ledger.relative_to(root)), guardStatus=guard)
        pairs = load(ledger)
        snapshots = {}
        seen = set()
        if raw:
            for pair in pairs:
                for run in pair.get("runs", []):
                    key = Path(run["id"]).name
                    require(key not in seen and key not in ("", ".", ".."), "duplicate or unsafe run id")
                    seen.add(key)
                    measured = raw(run)
                    require(math.isclose(measured["value"], run["value"], abs_tol=0.0005)
                            and measured["samples"] == run["samples"], "raw mismatch " + run["id"])
                    snapshots[run["id"]] = measured
        if ready:
            receipt = load(ready)
            require(receipt["verdict"] == "ready" and receipt["planSha256"] == digest(plan), "bad original preflight")
        spec_file = output / (name + ".spec.json")
        spec_file.write_text(json.dumps(spec, indent=2))
        proc = subprocess.run(["node", tools / "perf-experiment.mjs", "--historical", spec_file, plan, ledger],
                              text=True, capture_output=True, check=False)
        require(proc.returncode in (0, 1), str(proc.stdout or proc.stderr))
        result = json.loads(proc.stdout)
        require(result["acceptance"] is False, "backtest cannot grant acceptance")
        report = result["comparison"]
        (output / (name + ".json")).write_text(json.dumps(dict(result=result, raw=snapshots), indent=2))
        results[name] = dict(decision=result["decision"], pairs=report["valid"], delta=report["delta"]["median"],
                             unit=report["unit"], rawRuns=len(snapshots))
        return snapshots

    def raw_memory(path, legacy=False):
        def read(run):
            require(Path(run["id"]).name == run["id"], "invalid run name")
            folder = path / run["id"]
            if not legacy:
                require(load(folder/"data.json")["arm"] == run["side"], "wrong memory arm")
            return footprint(folder, legacy)
        return read

    def raw_typing(path, legacy=False):
        def read(run):
            data = load(path / Path(run["id"]).name)
            require(data["side"] == ("baseline" if run["side"] == "A" else "candidate"), "wrong input side")
            result = key_latency(data, legacy)
            if legacy:
                require(round(result["value"], 3) == run["guards"]["input"]["value"], "guard mismatch")
            return result
        return read

    def first_word(run):
        d = load(root/"first-word-ea0b4b73/native1/runs"/Path(run["id"]).name)
        require(d["side"] == ("base" if run["side"]=="A" else "candidate") and d["usesMetal"]
                and not d["externalFocusInterrupted"] and not d["errors"], "first word integrity")
        obs = d["observations"]
        require(len(obs) == 10 and all(o["valid"] for o in obs), "missing observation")
        return dict(value=statistics.median(o["totalMs"] for o in obs), samples=len(obs))

    def slope(run):
        path = root/"scale-ea0b4b73/native1/final-run"/Path(run["id"]).name
        s = load(path/"side_summary.json")
        require(s["side"] == ("base" if run["side"]=="A" else "candidate") and s["valid_for_timing"]
                and s["functional_ok"] and not s["functional_issues"], "invalid scaling run")
        medians = []
        for k in (5, 20):
            series = [json.loads(line)["phys_footprint_b"] for line in (path/f"rest{k}_window.jsonl").read_text().splitlines()]
            require(len(series)==240 and min(series)>0, "incomplete memory window")
            medians.append(statistics.median(series))
        return dict(value=(medians[1]-medians[0])/15e6, samples=240)

    for name, change in [("A4", "flush first text"), ("A10", "defer sidebar rows"), ("A7-Metal-A8", "two drawables")]:
        typing = name == "A7-Metal-A8"
        experiment(name, old/(name+".plan.json"), old/(name+".attempts.json"), "primary",
                   "lower the cost on the measured path", change, "unknown",
                   raw_typing(root/"metal-72de39b0/native2/a8/raw", True) if typing else (first_word if name == "A4" else slope))
    path = stream / "native2"
    experiment("markdown", path/"plan.json", path/"attempts.json", "primary",
               "hidden parsers keep memory resident", "release offscreen parsers", "pass",
               raw_memory(path/"runs", True), path/"ready.json")
    def visual_guard(path):
        screen = path/"switch-sck-scroll"
        checks = load(screen/"audit-sck-4.json")
        pairs = load(screen/"visual-comparison.json")
        require(len(checks)==4 and len(pairs)==2, "incomplete pilot visual evidence")
        if not all(r["valid"] and not r["issues"] for r in checks):
            return "fail"
        for pair in pairs:
            if not (pair["allCountsExact"] and pair["allGeomExact"] and pair["allStylesExact"]
                    and pair["echoA"]["passed"] and pair["echoB"]["passed"] and len(pair["tabs"])==5):
                return "fail"
            if any(t["pixels"][region]["diffPx"] for t in pair["tabs"]
                   for region in ("header","body","composerCaretMasked")):
                return "fail"
        return "pass"

    for name, change in [("gpu-immediate", "purge unlocked Skia cache"),
                         ("rebuild-pilot", "increase warm cache to four"),
                         ("tab-cost", "narrow selector ownership")]:
        path = stream/name/"native"
        experiment(name, path/"plan-5ms.json", path/"attempts-5ms.json", "same-resource",
                   "reduce physical memory during immediate returns", change, visual_guard(path) if name == "tab-cost" else "unknown",
                   raw_memory(path/"runs-5ms"), path/"ready-5ms.json")

    # Keep production and historical diagnostic decisions separate. Never train the decision on these outcomes.
    path = prod / "gate2-a7"
    primary = {}
    for pair in load(path/"attempts-50ms.json"):
        for run in pair.get("runs", []):
            require(run["id"] not in primary, "duplicate memory run")
            item = raw_memory(path/"runs-50ms")(run)
            require(item["value"] == run["value"] and item["samples"] == run["samples"], "P95 mismatch")
            primary[run["id"]] = item
    for directory, suffix in [(path, "-50ms"), (prod/"gate1-a8/a8", "")]:
        args = [directory/(key + suffix + ".json") for key in ("plan", "attempts", "ready")]
        audit = subprocess.run(["node",tools/"perf-check.mjs",*args],text=True,capture_output=True)
        report = json.loads(audit.stdout)
        require(report == load(directory/("report"+suffix+".json")), "historical checker report differs")
        require(report["valid"] == 5 and report["verdict"] in (("pass",) if suffix else ("pass","inconclusive")),
                "holdout mismatch")
    sides = ["baseline", "candidate"]
    memory = [[v["value"] for k,v in primary.items() if k.endswith("-"+s)] for s in "AB"]
    require(all(len(side)==5 for side in memory), "missing production pairs")
    folder = prod/"gate1-a8/a8"
    seen, pixels = set(), {s: [] for s in sides}
    for pair in load(folder/"attempts.json"):
        for run in pair.get("runs", []):
            key = Path(run["id"]).name
            data = load(folder/"raw"/key)
            ident = (data["side"], data["runId"])
            require(ident not in seen, "duplicate typing replay")
            seen.add(ident)
            measured = raw_typing(folder/"raw")(run)
            require(abs(measured["value"]-run["value"]) < 0.001, "typing ledger mismatch")
            pixels[data["side"]].extend(measured["pixels"])
    require(all(len(v)==300 for v in pixels.values()), "missing typing samples")
    switching = []
    for side in sides:
        medians = []
        for i in range(1,6):
            data = load(root/f"desktop-a11-a8/next/final/raw/a11-{side}-r{i}.json")
            require((data["side"],data["runId"])==(side,i), "switch run mismatch")
            medians.append(switch_latency(data)["value"])
        switching.append(statistics.median(medians))
    results["holdout"] = dict(peakMB=[statistics.median(v["peak"] for k,v in primary.items() if k.endswith("-"+s)) for s in "AB"],
                              memoryMB=list(map(statistics.median, memory)),
                              typingP95ms=[p95(pixels[s]) for s in sides], switchMs=switching)
    summary = dict(provenance="historical_secondary", acceptance=False, results=results)
    (output/"summary.json").write_text(json.dumps(summary, indent=2)+"\n")
    print(json.dumps(summary, indent=2))


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("archives", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--tools", type=Path, default=Path.home()/".agents/skills/octopus-poteto-mode/scripts")
    args = cli.parse_args()
    replay(args.archives, args.tools, args.output)
