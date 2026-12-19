# A8 native input echo

Use a8 under the [native workflow](performance-map.md). The Release JIT entry point activates its own 1200 × 800 point window at 2×, streams five replies, sends 60 native key events 250 ms apart and watches compositor frame timestamps via ScreenCaptureKit. Every probe including the first must have the expected text and a changed region. Require five exact 4,800-character replies, focus and no missed keys.

```sh
python3 -B "$V/scripts/audit.py" a8 "$C/runs/1/A/data.json"
```

Use pooledP95ms in cohort.json for the guard. For five pairs this uses 300 events per build. Per-run P95 comparison alone does not decide the guard. Run the ordinary test host with OCTOPUS_DESKTOP_A8_RESULTS set to the platform path-separated list of only the clean candidate data.json files from the completed ledger. Verify one test ran with no skips.

```sh
FILES=$(python3 -B -c 'import json,os,sys; print(os.pathsep.join(os.path.join(sys.argv[1],r["id"],"data.json") for a in json.load(open(sys.argv[1]+"/attempts.json")) for r in a.get("runs",[]) if r["side"]=="B"))' "$C")
OCTOPUS_DESKTOP_A8_RESULTS="$FILES" "$HEAD_TREE/tests/Octopus.App.Tests/bin/Release/net11.0/Octopus.App.Tests" -class Octopus.App.Tests.AgentGui.DesktopTypingLatencyTests
```

Build the ordinary Release test host in HEAD_TREE first. Never pass an interrupted pair or duplicate file. Retain raw text checks, timestamps and screenshots. Confirm the original case's latency limit separately.
