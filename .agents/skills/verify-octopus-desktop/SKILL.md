---
name: verify-octopus-desktop
description: "Verify Octopus desktop behavior in isolated Avalonia tests and investigate native macOS streaming memory (A7), typing (A8), and long conversation switching (A11)."
---

# Verify Octopus desktop

Read [environment and isolation](references/environment.md) first. Run commands from the Octopus checkout containing this skill. Use Python 3.10+, Node 18+, and the SDK selected by global.json. On macOS with a local SDK, set DOTNET_ROOT to its directory and prepend it to PATH. Never launch the ordinary app against the user's data.

## Baseline, readiness and cleanup

Use an unmodified checkout in BASE. A separate candidate checkout in HEAD_TREE is needed for native comparisons. Choose a fresh evidence directory on each invocation.

```sh
V="$PWD/.agents/skills/verify-octopus-desktop"
T="$HOME/.agents/skills/octopus-poteto-mode/scripts"
BASE="${BASE:-$PWD}"
mkdir -p "$PWD/artifacts"
E="$(mktemp -d "$PWD/artifacts/desktop-check.XXXXXXXX")"
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
(cd "$BASE" && dotnet build tests/Octopus.App.Tests -c Release)
python3 -B "$V/scripts/preflight.py" smoke "$BASE" "$E/smoke"
python3 -B -m unittest discover -s "$V/tests"
```

The ordinary test host must discover and execute each class with no errors, failures or skips. Each host exits after its run and disposes its in-memory state. Keep the logs in E. No live application, credential store or persistent settings are needed. For complete App tests use the repository's tools/run-app-tests.sh.

## Feature recipes

| Entry | Action and observable | Retain |
| --- | --- | --- |
| Composer layout | Open the local and remote composer at several widths. Check computed dimensions, wrapping and overflow. | AgentGui.ComposerLayoutTests.log |
| Inline skills | Type the skill trigger, select a completion by mouse and keyboard, then continue typing. The presenter and draft agree and the fake agent receives no prompt. | AgentGuiInlineSkillTests.log |
| Safe write | Change the terminal font using the picker and custom stack input. Check the saved value through the in-memory settings store after flushing and resetting. | Settings.TerminalFontPickerTests.log |
| Streaming memory | [A7](references/memory.md) measures the process footprint during five streams and immediate tab returns. | Samples, work checks, peak and sustained P95 |
| Typing and switching | [A8](references/input-latency.md) and [A11](references/rendering.md) verify a real window, frames and text. | Raw key echoes, marker checks, scroll steps and screenshots |

Use [the comparison workflow](references/performance-map.md) for building and scheduling. Start with the guard most likely to regress. Use the general experiment decision before production work. Rebuild independently reviewed changes and collect fresh acceptance data. Read [known pitfalls](references/known-pitfalls.md) before interpreting a number.

## Offline replay

With the historical evidence archive mounted at ARCHIVES, run the following. No screen or running app is needed. This optional archive is local and gitignored. Missing raw inputs are a blocked replay, never a successful verification.

```sh
python3 -B "$V/scripts/backtest.py" "$ARCHIVES" "$E/replay" --tools "$T"
```

The adapter reads old layouts, checks raw measurements against their ledgers and outputs historical decisions. A separate holdout includes the production memory and typing cohorts and an earlier long-thread comparison. The latter concerns a different change. These numbers cannot certify a new revision.

To run the archive regression suite, set OCTOPUS_PERF_ARCHIVES to the archive directory. The extra scheduling test takes OCTOPUS_RESUME_FIXTURE pointing at a new, preflighted A8 cohort with the pinned A and B builds. It exercises restart and tamper handling in a disposable folder without starting either build.

```sh
OCTOPUS_PERF_ARCHIVES="$ARCHIVES" OCTOPUS_RESUME_FIXTURE="$C" python3 -B -m unittest discover -s "$V/tests" -v
```
