"""Capture one native run from a verified probe. Requires exclusive use of the desktop."""
import argparse
import ctypes
import fcntl
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time

from audit import footprint, key_latency, load, require, switch_latency
from build import digest, manifest
from preflight import isolated, pinned, unlocked
from plan import environment
from resume import status


def fixtures(folder):
    folder.mkdir()
    for i in range(1, 6):
        lines = [f"## Stream {i} section {j}\n\nOffline **reply** for item {j}.\n\n"
                 f"```cs\nvar n = {j};\n```\n\n" for j in range(1000)]
        text = "".join(lines)[:57600]
        require(len(text) == 57600, "short fixture")
        (folder/f"stream-{i}.jsonl").write_text(json.dumps({"blocks": [{"text": text}]})+"\n")
    with (folder/"long.jsonl").open("w") as out:
        print('{"type":"session"}', file=out)
        for i in range(1001):
            text = f"Step {i+1} of 1000. Checked the invoice line items before recomputing the **total**."
            print(json.dumps({"blocks": [{"text": text if i < 1000 else "LONGTHREAD-END"}]}), file=out)


def swap():
    return subprocess.check_output(["/usr/sbin/sysctl", "-n", "vm.swapusage"], text=True).strip()


def wait_for(proc, file, deadline):
    while time.monotonic() < deadline and proc.poll() is None:
        unlocked()
        if file.is_file() and file.stat().st_size:
            return file.read_text().split()
        time.sleep(.025)
    raise RuntimeError("missing " + file.name)


def capture(mode, host, output, side, run, cadence):
    data = output/"data.json"
    fx = output/"fixtures"
    fixtures(fx)
    if mode == "a7":
        cmd = [host/"Octopus", "--mode", "a7-production", "--arm", side, "--return-order", "forward",
               "--fixtures", fx, "--ticks", "3600", "--stagger", "2000", "--interval", str(cadence),
               "--output", output/"data"]
        sampler = ctypes.CDLL(str(host/"libsample.dylib"))
        sampler.snapshot.argtypes = [ctypes.c_int, ctypes.POINTER(ctypes.c_uint64)]
        buf = (ctypes.c_uint64 * 8)()
    else:
        cmd = [host/"Octopus.App.Tests", "--mode", mode, "--side", "baseline" if side == "A" else "candidate",
               "--run", str(run), "--output", data, "--screenshots", output/"screenshots"]
        cmd.extend(["--fixtures", fx] if mode == "a8" else ["--fixture", fx/"long.jsonl", "--reps", "5"])
    with tempfile.TemporaryDirectory() as tmp, (output/"app.log").open("w") as log:
        env = isolated(Path(tmp))
        unlocked()
        proc = subprocess.Popen(cmd, cwd=tmp, env=env, stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic()+300
            if mode == "a7":
                pid, window, start = map(int, wait_for(proc, output/"data.ready", time.monotonic()+45))
                require(pid == proc.pid and window > 0 and start > 0, "owned child mismatch")
                before = swap()
                wait_for(proc, output/"data.start", time.monotonic()+45)
                next_sample = time.monotonic()
                with (output/"samples.jsonl").open("w") as samples:
                    while proc.poll() is None:
                        unlocked()
                        require(time.monotonic() < deadline, "sampling timeout")
                        status = sampler.snapshot(proc.pid, buf)
                        if proc.poll() is not None:
                            break
                        require(status == 0 and buf[7] == start and buf[5] > 0, "sample identity or status")
                        print(json.dumps(list(buf)), file=samples)
                        next_sample = max(next_sample+.05, time.monotonic())
                        time.sleep(max(0, next_sample-time.monotonic()))
                (output/"summary.json").write_text(json.dumps(dict(rc=proc.returncode, swap=[before, swap()])))
            else:
                while proc.poll() is None:
                    unlocked()
                    require(time.monotonic() < deadline, "capture timeout")
                    time.sleep(.1)
            unlocked()
            require(proc.returncode == 0, f"host exit {proc.returncode}")
        finally:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait()
    d = load(data)
    if mode == "a7":
        require(d["arm"] == side and d["intervalMs"] == cadence and d["renderer"]["selfStartAbstime"] == start,
                "wrong arm, cadence or process")
        return footprint(output)
    require(d["runId"] == run and d["side"] == ("baseline" if side == "A" else "candidate"), "wrong run")
    return (key_latency if mode == "a8" else switch_latency)(d)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("build", type=Path)
    parser.add_argument("sha256")
    parser.add_argument("side", choices=["A", "B"])
    parser.add_argument("attempt", type=int)
    parser.add_argument("output", type=Path)
    parser.add_argument("--tools", type=Path, default=Path.home()/".agents/skills/octopus-poteto-mode/scripts")
    parser.add_argument("--accelerated", action="store_true", help="diagnostic 5 ms A7 peak only")
    args = parser.parse_args()
    mode, host = pinned(args.build.resolve(), args.sha256)
    require(args.attempt > 0 and (not args.accelerated or mode == "a7"), "invalid schedule")
    out = args.output.resolve()
    env = environment(mode, "a7-peak-5ms" if args.accelerated else mode)
    root = args.build.resolve().parent
    plan = load(root/"plan.json")
    require(load(root/"ready.json")["planSha256"] == digest(root/"plan.json")
            and plan["environment"] == env and plan[args.side]["sha256"] == args.sha256
            and out == root/"runs"/str(args.attempt)/args.side, "invalid receipt, output path or host")
    # Use the per-user macOS temporary directory and release the advisory lock on exit.
    base = Path(subprocess.check_output(["/usr/bin/getconf", "DARWIN_USER_TEMP_DIR"], text=True).strip())
    require(base.is_absolute() and base.stat().st_uid == os.getuid(), "missing private temporary directory")
    with (base/"octopus-desktop-perf.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        scheduled = status(root, args.tools)
        require(scheduled["state"] == "next" and scheduled["side"] == args.side
                and scheduled["attempt"] == args.attempt and scheduled["output"] == str(out), "wrong run order")
        unlocked()
        out.mkdir(parents=True, exist_ok=False)
        meta = dict(mode=mode, side=args.side, attempt=args.attempt, build=args.sha256,
                    accelerated=args.accelerated, environment=env, runner=digest(Path(__file__)))
        (out/"start.json").write_text(json.dumps(meta))
        try:
            measured = capture(mode, host, out, args.side, args.attempt, 5 if args.accelerated else 50)
            pinned(args.build.resolve(), args.sha256)
            report = dict(**meta, **measured, fixtures=manifest(out/"fixtures"), raw=digest(out/"data.json"))
            if mode == "a7":
                report["summary"] = digest(out/"summary.json")
                report["timeline"] = digest(out/"samples.jsonl")
            (out/"result.json").write_text(json.dumps(report, indent=2))
            print(json.dumps(report))
        except (Exception, KeyboardInterrupt) as error:
            (out/"failure.json").write_text(json.dumps(dict(**meta, reason=str(error))))
            raise


if __name__ == "__main__":
    main()
