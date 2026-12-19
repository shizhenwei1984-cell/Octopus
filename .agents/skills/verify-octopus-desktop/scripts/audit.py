"""Recompute desktop measurements from raw samples. Never infer a capture from a summary."""
import argparse
import bisect
import json
import math
from pathlib import Path
from statistics import median


class Invalid(ValueError):
    pass


def require(ok, reason):
    if not ok:
        raise Invalid(reason)


def load(path):
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def number(x):
    return type(x) in (int, float) and math.isfinite(x) and x > 0


def p95(values):
    require(values and all(map(number, values)), "missing or invalid samples")
    return sorted(values)[math.ceil(len(values) * 0.95) - 1]


def key_latency(d, legacy=False):
    require(d.get("mode") == "a8", "not a typing capture")
    require(d["platformName"] == "Avalonia.Native.WindowImpl" and d["renderScaling"] == 2, "wrong surface")
    if not legacy:
        require(d["metal"]["HardwareMetal"] and d["captureMethod"].startswith("ScreenCaptureKit")
                and d["preProbeInputFocused"] and d["preProbeWindowActive"], "renderer, capture or focus")
    require(d["totalProbes"] == 60 and d["intervalMs"] == 250 and d["streamCount"] == 5
            and d["allStreamsArrived"] and d["finalTextOk"] and not d["focusEvents"]
            and d["missed"] == d["errors"] == 0, "typing or focus failure")
    require(sorted(s["stream"] for s in d["streamChecks"]) == [1, 2, 3, 4, 5]
            and all(s["exactMatch"] and s["receivedLen"] == 4800 for s in d["streamChecks"]), "incomplete streams")
    samples = d["samples"]
    require(len(samples) == 60 and all(x["probe"] == i and x["textOk"] and x["pixelOk"]
            and x["changedPixels"] > 0 and x["presenterVisible"] and 0 < x["textChangedMs"] <= x["pixelPtsMs"] for i, x in enumerate(samples)), "bad echo")
    values = [x["pixelPtsMs"] for x in samples]
    return dict(value=p95(values), samples=len(values), pixels=values)


def switch_latency(d):
    require(d.get("mode") == "a11", "not a switch capture")
    require(d["platformName"] == "Avalonia.Native.WindowImpl" and d["renderScaling"] == 2
            and d["focusOk"] and d["inputOk"] and not d["errors"], "window or input failed")
    require((d["toolCallCount"], d["fixtureMessages"], d["segmentCount"]) == (1000, 1001, 2001), "wrong workload")
    require(all(d["resize"][key] for key in ("preResizeOk", "resizeSmallOk", "resizeBackOk")), "resize failed")
    reps = d["reps"]
    require(len(reps) == 5, "missing switch")
    for i, x in enumerate(reps):
        require(x["rep"] == i and x["clickTargetKind"] == "DockTab" and x["markerOk"] and x["returnedMarkerOk"]
                and x["backOk"] and x["movedUpPx"] >= 999 and len(x["wheelSteps"]) == 20
                and number(x["visibleMarkerPtsMs"]) and x["visibleMarkerPtsMs"] >= x["markerUiReadyMs"],
                "incomplete switch, scroll or frame")
    values = [x["visibleMarkerPtsMs"] for x in reps]
    return dict(value=median(values), samples=len(values), switches=values)


def timeline(rows, identity):
    require(number(identity) and rows and all(len(r) >= 8 and r[7] == identity and number(r[5])
            for r in rows), "process identity or footprint")
    times = [r[0] for r in rows]
    require(all(0 < y-x <= 500_000_000 for x, y in zip(times, times[1:])), "sample gap")
    return times


def nearest_p95(rows, start, identity):
    times = timeline(rows, identity)
    indices = []
    for n in range(720):
        target = start + n * 250_000_000
        j = bisect.bisect_left(times, target)
        idx = min(range(max(0, j-1), min(len(times), j+1)), key=lambda k: abs(times[k]-target))
        require(abs(times[idx]-target) <= 250_000_000, "grid not covered")
        indices.append(idx)
    require(len(set(indices)) == 720, "duplicate or missing grid samples")
    return p95([rows[i][5] / 1e6 for i in indices])


def footprint(folder, legacy=False):
    d = load(folder / "data.json")
    summary = load(folder / "summary.json")
    rows = [json.loads(line) for line in (folder / "samples.jsonl").read_text().splitlines()]
    r = d["renderer"]
    require(r["platformImpl"] == "Avalonia.Native.WindowImpl" and r["metalDevice"] and not r["metalIsHeadless"]
            and (r["winWidth"], r["winHeight"], r["scale"]) == (1200, 800, 2), "wrong renderer or geometry")
    require(d["counts"] == [3600]*5 and d["matches"] == d["views"] == [True]*5, "missing stream content")
    require(summary["rc"] == 0 and len(summary["swap"]) == 2 and len(set(summary["swap"])) == 1, "exit or swap")
    require(d["focused"] and d["selected"] and not d["lostFocus"] and d["samples"]
            and all(x["isKey"] for x in d["samples"]), "focus interrupted")
    # Opening and returning intentionally select other tabs. The key window must stay active throughout.
    steady = [x for x in d["samples"] if legacy or x["phase"] in ("steady_overlap", "completing")]
    require(steady and all(x["front"] for x in steady), "wrong tab during overlap")
    times = timeline(rows, r["selfStartAbstime"])
    if legacy:
        require(len(rows) >= 720 and abs(times[719]-times[0]-179.75e9) <= 1e9
                and min(d["ends"])-max(d["starts"]) >= 150000, "legacy coverage")
        return dict(value=p95([x[5]/1e6 for x in rows[:720]]), samples=720)
    require(d["intervalMs"] in (5, 50) and d["ticks"] == 3600 and d["staggerMs"] == 2000
            and not d["sckEnabled"] and d["preReturnIdleMs"] == d["settleAfterTasksMs"] == 0, "workload drift")
    require(d["postVerifyMarginMs"] >= 3000 and d["focusedAtHorizon"] and d["activeIsLastAtHorizon"],
            "incomplete return")
    first = min(d["lastDeltaNs"])
    start, end = first - 2e9, d["horizonNs"]
    window = [r for r in rows if start <= r[0] <= end]
    require(len(window) >= 350 and window[0][0]-start <= 2e8 and end-window[-1][0] <= 2e8
            and abs(end-d["allTasksDoneNs"]-12e9) <= 2e8
            and all(b[0]-a[0] <= 2e8 for a, b in zip(window, window[1:])), "peak coverage")
    peak = max(x[5] for x in window)/1e6
    if d["intervalMs"] == 5:
        return dict(value=peak, samples=len(window), peak=peak, diagnostic=True)
    require(first-max(d["startsNs"]) >= 150e9, "insufficient overlap")
    return dict(value=nearest_p95(rows, d["runStartNs"], r["selfStartAbstime"]), samples=720, peak=peak)


def verify_resume(attempts, count, cap, first="AB"):
    require(first in ("AB", "BA") and 0 < count <= cap and len(attempts) < cap, "bad schedule or cap reached")
    order, valid = first, 0
    for i, a in enumerate(attempts, 1):
        require(a.get("attempt") == i and valid < count, "ledger order or excess rows")
        if "interruption" in a:
            require(set(a) == {"attempt", "interruption", "evidence"} and
                    all(isinstance(a[k], str) and a[k].strip() for k in ("interruption", "evidence")),
                    "missing interruption evidence")
            continue
        runs = a.get("runs", [])
        require("".join(r["side"] for r in runs) == order and all(r["errors"] == 0 for r in runs),
                "partial or failed pair requires review")
        valid += 1
        order = order[::-1]
    require(valid < count, "cohort already complete")
    return len(attempts)+1, order


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("mode", choices=["a7", "a8", "a11"])
    cli.add_argument("raw", type=Path)
    args = cli.parse_args()
    try:
        if args.mode == "a7":
            result = footprint(args.raw)
        else:
            result = (key_latency if args.mode == "a8" else switch_latency)(load(args.raw))
        print(json.dumps(result, allow_nan=False))
    except (ValueError, KeyError, TypeError, OSError, IndexError) as error:
        cli.error(str(error))
