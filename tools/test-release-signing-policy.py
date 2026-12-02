#!/usr/bin/env python3
import importlib.util
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("release_signing_policy", ROOT / "tools/check-release-signing-policy.py")
POLICY = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(POLICY)


class ReleaseSigningPolicyTests(unittest.TestCase):
    def env(self, omit=()):
        return {name: "fixture" for name in POLICY.REQUIRED_CREDENTIALS if name not in omit}

    def test_release_channels(self):
        self.assertEqual("stable", POLICY.channel_of("v1.2.3"))
        self.assertEqual("preview", POLICY.channel_of("v1.2.3-preview.4"))
        self.assertIsNone(POLICY.channel_of("v1.2"))
        self.assertIsNone(POLICY.channel_of("0.0.0-dev"))

    def test_credentials_pass_with_fixture_values(self):
        self.assertEqual(0, POLICY.check_credentials("v1.2.3", "tag", self.env()))
        self.assertEqual(0, POLICY.check_credentials("v1.2.3-preview.1", "tag", self.env()))

    def test_credentials_fail_closed_and_print_only_names(self):
        self.assertEqual(1, POLICY.check_credentials("v1.2.3", "tag", self.env(omit=("WINDOWS_CERTIFICATE", "UPDATE_SIGNING_KEY"))))

    def test_non_tag_dry_run_keeps_unsigned_packages_usable(self):
        self.assertEqual(0, POLICY.check_credentials("0.0.0-dev", "branch", {}))

    def test_yaml_syntax_rejects_unquoted_powershell_call_operator(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "release.yml"
            path.write_text("run: & ./tools/sign-windows.ps1 -SourceDir build\n", encoding="utf-8")
            errors = []
            POLICY.check_yaml_syntax(path, errors)
            self.assertTrue(errors)
            self.assertIn("YAML syntax error", errors[0])

    def test_actual_workflow_static_policy(self):
        self.assertEqual(0, POLICY.check_workflow(ROOT))


if __name__ == "__main__":
    unittest.main()
