"""Optional archive checks. The archive is neither installed nor uploaded."""
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from io import StringIO

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from audit import Invalid, footprint, key_latency, load
from backtest import replay
from build import digest
from resume import status

ROOT = os.environ.get("OCTOPUS_PERF_ARCHIVES")
TOOLS = Path.home()/".agents/skills/octopus-poteto-mode/scripts"


@unittest.skipUnless(ROOT, "Requires an explicit historical archive")
class ArchiveReplay(unittest.TestCase):
    def test_decisions_and_separate_holdout(self):
        with tempfile.TemporaryDirectory() as tmp, redirect_stdout(StringIO()):
            out = Path(tmp)/"results"
            replay(Path(ROOT), TOOLS, out)
            d = load(out/"summary.json")
            self.assertFalse(d["acceptance"])
            self.assertEqual(d["provenance"], "historical_secondary")
            results = d["results"]
            holdout = results.pop("holdout")
            self.assertEqual({k:r["decision"] for k,r in results.items()}, {
                "A4": "INVESTIGATE", "A10": "INVESTIGATE", "A7-Metal-A8": "REJECT",
                "markdown": "INVESTIGATE", "gpu-immediate": "INVESTIGATE",
                "rebuild-pilot": "REJECT", "tab-cost": "IMPLEMENT"})
            self.assertEqual(sum(r["rawRuns"] for r in results.values()),64)
            self.assertEqual([round(x,2) for x in holdout["memoryMB"]],[484.28,449.22])
            self.assertEqual([round(x,2) for x in holdout["typingP95ms"]],[21.54,21.60])
            self.assertEqual([round(x,2) for x in holdout["switchMs"]],[3159.38,42.28])

    def test_interrupted_candidate_remains_excluded(self):
        bad = Path(ROOT)/"style-6da06c21/native/gate2-a7/runs-50ms/prod50-1-B"
        with self.assertRaises(Invalid):
            footprint(bad)


@unittest.skipUnless(os.environ.get("OCTOPUS_RESUME_FIXTURE") and ROOT, "Requires pinned local test builds")
class OfflineScheduling(unittest.TestCase):
    def test_rollback_and_changed_evidence(self):
        # Exercise resume on disposable copies of archived events, never in a real measurement ledger.
        from build import manifest
        from measure import fixtures
        source = Path(os.environ["OCTOPUS_RESUME_FIXTURE"])
        raw = Path(ROOT)/"style-6da06c21/native/gate1-a8/a8/raw"
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            for side in "AB":
                (root/side).symlink_to(source/side, target_is_directory=True)
            for name in ("plan.json","ready.json"):
                (root/name).write_bytes((source/name).read_bytes())
            plan = load(root/"plan.json")
            def populate(side, label):
                folder = root/"runs/1"/side
                folder.mkdir(parents=True)
                fixtures(folder/"fixtures")
                data = folder/"data.json"
                data.write_bytes((raw/f"a8-{label}-r1.json").read_bytes())
                info = dict(**key_latency(load(data)), side=side, mode="a8", attempt=1,
                            build=plan[side]["sha256"], accelerated=False, raw=digest(data),
                            environment=plan["environment"], runner=plan["environment"]["runner"]["measure"],
                            fixtures=manifest(folder/"fixtures"))
                (folder/"result.json").write_text(json.dumps(info))
            self.assertEqual(status(root, TOOLS)["side"], "A")
            populate("A","baseline")
            self.assertEqual(status(root, TOOLS)["side"], "B")
            populate("B","candidate")
            self.assertEqual(status(root, TOOLS)["order"], "BA")
            (root/"runs/1/A/data.json").write_text("{}")
            with self.assertRaises(Invalid):
                status(root, TOOLS)
            proof = root/"runs/1/evidence.txt"
            proof.write_text("synthetic interruption for scheduling test")
            incident = root/"runs/1/interruption.json"
            incident.write_text(json.dumps(dict(kind="lock", sha256=digest(proof))))
            self.assertEqual(status(root, TOOLS)["order"], "AB")
            proof.write_text("changed")
            with self.assertRaises(Invalid):
                status(root, TOOLS)
