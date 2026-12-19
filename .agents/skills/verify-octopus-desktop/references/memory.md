# A7 physical footprint

Use a7 under the [native workflow](performance-map.md). The NativeAOT entry point seeds the tab workload, sends five staggered synthetic replies and returns immediately after completion. Require 3,600 chunks of 16 characters per stream, five exact replies and views, focus, a constant swap reading, Metal, a 1200 × 800 point window at 2× and steady overlap of at least 150 seconds at normal cadence.

```sh
python3 -B "$V/scripts/audit.py" a7 "$C/runs/1/A"
```

Use raw samples.jsonl, data.json and summary.json. Match the process start token throughout. The 180-second metric is the 684th smallest of 720 distinct samples nearest the 4 Hz grid. Report the median of the per-run P95 values in decimal MB and paired differences. Separately report the peak from two seconds before the first final delta through twelve seconds after all sends. Require at least 350 peak samples, gaps of at most 200 ms and three seconds of post-verification coverage. Keep screens and profiling out of timed memory measurements.

The accelerated 5 ms cadence only measures the peak under stress. It cannot establish sustained savings. Normal cadence is 50 ms. Inspect both peak and residuals after tab return. Verify visual behavior separately.
