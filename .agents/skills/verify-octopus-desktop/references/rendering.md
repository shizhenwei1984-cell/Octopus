# A11 long conversation switching

Use a11 under the [native workflow](performance-map.md). The JIT harness opens a 1600 × 1000 point window and replays 1,000 tool calls interleaved with 1,001 text blocks. It clicks the real dock tab five times, checks an end marker, scrolls 1,000 pixels up and back, resizes and types into the composer.

```sh
python3 -B "$V/scripts/audit.py" a11 "$C/runs/1/A/data.json"
```

Use the first captured frame after the UI reports marker readiness. This observation does not perform OCR. An earlier changed frame can be a transition. Inspect screenshots, return pinning, scroll work, focus and all marker checks. Report per-run medians separately from pooled distributions. This path does not verify every application panel or every dynamic style. For a style change, separately compare stable header, content and composer pixels and document volatile clock or caret regions.
