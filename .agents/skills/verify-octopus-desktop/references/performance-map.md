# Native comparison workflow

Set V, E and T as in the [skill](../SKILL.md). Set HEAD_TREE to a second clean checkout and set MODE to a7, a8 or a11. Record the rendering backend, hardware and load, check for occlusion and identify the guarded behavior. Measure variability with repeated controls before choosing NOISE in the primary unit. Choose one new cohort folder for each mode and cadence.

```sh
C="$E/$MODE"
python3 -B "$V/scripts/build.py" "$MODE" "$BASE" "$C/A"
python3 -B "$V/scripts/build.py" "$MODE" "$HEAD_TREE" "$C/B"
python3 -B "$V/scripts/plan.py" "$C" --noise "$NOISE" --tools "$T"
python3 -B "$V/scripts/resume.py" "$C" --tools "$T"
```

For a sensitivity experiment on A7, append --accelerated to the plan and every measure command, in a separate folder. For a pilot also freeze a spec using the general skill's perf-experiment.mjs before measuring. The general comparison receipt and experiment receipt are different. Measure only one intervention. Stop if a guard fails.

## One run at a time

Inspect the next record. Set SIDE, PIN and ATTEMPT to its side, sha256 and attempt. The command opens a real foreground window. Run only in an available desktop slot. It refuses the wrong plan, order or binary. Repeat from resume after each run, including after a restart. The first pair is AB, then BA. Only complete valid pairs change the order.

```sh
python3 -B "$V/scripts/preflight.py" native "$C/$SIDE" "$PIN"
python3 -B "$V/scripts/measure.py" "$C/$SIDE" "$PIN" "$SIDE" "$ATTEMPT" "$C/runs/$ATTEMPT/$SIDE" --tools "$T"
python3 -B "$V/scripts/resume.py" "$C" --tools "$T"
```

Each run has its own start record and log. A7 checks ready PID and kernel start time. The screen harnesses wait for their own window and frames. Treat missing result.json, a failure file or unexplained focus loss as blocking. Preserve both sides. Only an independently documented external interruption can be replaced. Save the lock trace or operator confirmation as evidence.txt under the numbered attempt, alongside the run directories. Add interruption.json there with kind set to lock or confirmed-external and sha256 set to the exact digest of evidence.txt. Never create this record from slow timing or an unexplained failure. Recheck the build and resume the whole pair within the original cap.

## Completed cohort

```sh
python3 -B "$V/scripts/resume.py" "$C" --tools "$T" > "$C/cohort.json"
python3 -B -c 'import json,sys; print(json.dumps(json.load(open(sys.argv[1]))["attempts"],indent=2))' "$C/cohort.json" > "$C/attempts.json"
node "$T/perf-check.mjs" "$C/plan.json" "$C/attempts.json" "$C/ready.json" > "$C/report.json"
```

Review the raw data, errors and screen evidence as well as the checker. Each metric has its own plan. A separate A8 guard uses pooled samples. Failure of any required guard blocks acceptance even when another cohort improves. A diagnostic result is only a reason to consider a production implementation. Never reuse its data as acceptance.
