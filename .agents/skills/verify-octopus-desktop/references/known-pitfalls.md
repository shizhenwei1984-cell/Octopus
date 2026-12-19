# Measurement pitfalls

| Observation | What to test next |
| --- | --- |
| Fewer managed allocations | Check sustained physical footprint and residency. The allocator can retain pages. |
| Smaller Metal or Skia counters | Track process ledger changes and cache reconstruction after the first return. Do not add overlapping counters. |
| Faster warm return | Measure retained views during steady state, then force ordinary eviction and verify cold returns. |
| Reduced buffer count | Run the typing guard before spending time on memory acceptance. |
| Faster dispatch | Timestamp the first correct visible content and verify formatting and focus. |
| Narrower style scope | Test local and remote owners, realized popovers and visible selection state. Check computed properties on the actual option. |
| A locked screen or deactivated window | Preserve the entire attempt. Only documented interference permits replacement. |
| A restart or duplicate completion notification | Reconcile the recorded delivery, raw files, build pins and complete ledger. Do not silently count a second copy. |

These are hypotheses and checks. Measurements on one Mac do not predict another backend. A local synthetic workload does not imply a published benchmark result.
