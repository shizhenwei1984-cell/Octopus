import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
from audit import nearest_p95, verify_resume, key_latency, switch_latency, Invalid


class Checks(unittest.TestCase):
    def test_grid(self):
        rows = [[i*250_000_000, 0, 0, 0, 0, (i+1)*10**6, 0, 42] for i in range(720)]
        self.assertEqual(nearest_p95(rows, 0, 42), 684)
        with self.assertRaises(Invalid):
            nearest_p95(rows[:-1], 0, 42)
        with self.assertRaises(Invalid):
            nearest_p95(rows, 0, 41)
        with self.assertRaises(Invalid):
            nearest_p95(rows[:4]+rows[7:], 0, 42)

    def test_resume(self):
        a = dict(attempt=1, interruption="operator confirmed", evidence="incident.txt")
        self.assertEqual(verify_resume([a], 5, 8), (2, "AB"))
        with self.assertRaises(Invalid):
            verify_resume([dict(a, evidence="")], 5, 8)
        with self.assertRaises(Invalid):
            verify_resume([a], 1, 1)
        with self.assertRaises(Invalid):
            verify_resume([dict(attempt=1, runs=[dict(side="A", errors=1)])], 5, 8)

    def test_missing_data_cannot_pass(self):
        for check in key_latency, switch_latency:
            with self.assertRaises(Invalid):
                check({})

    def test_interrupted_ba_does_not_flip(self):
        rows = [dict(attempt=1, runs=[dict(side=s, errors=0) for s in "AB"]),
                dict(attempt=2, interruption="locked", evidence="lock.txt")]
        self.assertEqual(verify_resume(rows, 5, 8), (3, "BA"))
        with self.assertRaises(Invalid):
            verify_resume(rows + [dict(attempt=3, runs=rows[0]["runs"])], 5, 8)

    def test_false_echo_missing_probe_wrong_surface(self):
        data = dict(mode="a8", platformName="Avalonia.Native.WindowImpl", renderScaling=2,
                    metal={"HardwareMetal": True}, captureMethod="ScreenCaptureKit",
                    preProbeInputFocused=True, preProbeWindowActive=True, totalProbes=60,
                    intervalMs=250, streamCount=5, allStreamsArrived=True, finalTextOk=True,
                    focusEvents=[], missed=0, errors=0,
                    streamChecks=[dict(stream=i+1, receivedLen=4800, exactMatch=True) for i in range(5)],
                    samples=[dict(probe=i, pixelPtsMs=i+1, textChangedMs=.5, textOk=True, pixelOk=True,
                                  presenterVisible=True, changedPixels=100) for i in range(60)])
        self.assertEqual(key_latency(data)["value"], 57)
        for bad in [dict(focusEvents=["deactivated"]),dict(samples=data["samples"][1:]),
                    dict(metal={"HardwareMetal":False}),dict(missed=1)]:
            with self.assertRaises(Invalid):
                key_latency({**data, **bad})
        data["samples"][0]["changedPixels"] = 0
        with self.assertRaises(Invalid):
            key_latency(data)

    def test_lock_prevents_start(self):
        from unittest.mock import patch
        from preflight import unlocked
        with patch("preflight.platform.system", return_value="Darwin"), \
             patch("preflight.platform.machine", return_value="arm64"), \
             patch("preflight.state", return_value="locked"):
            with self.assertRaises(Invalid):
                unlocked()

    def test_switch_requires_marker_after_ui(self):
        d = dict(mode="a11", platformName="Avalonia.Native.WindowImpl", renderScaling=2,
                 focusOk=True, inputOk=True, errors=[], toolCallCount=1000, fixtureMessages=1001, segmentCount=2001,
                 resize=dict(preResizeOk=True,resizeSmallOk=True,resizeBackOk=True),
                 reps=[dict(rep=i, clickTargetKind="DockTab", markerOk=True, returnedMarkerOk=True,
                            backOk=True, movedUpPx=1000, wheelSteps=[0]*20,
                            visibleMarkerPtsMs=30+i, markerUiReadyMs=25) for i in range(5)])
        self.assertEqual(switch_latency(d)["value"],32)
        d["reps"][0]["visibleMarkerPtsMs"]=18
        with self.assertRaises(Invalid):
            switch_latency(d)
