#!/usr/bin/env python3
"""Local and CI checks for the fail-closed release signing policy.

The credential mode prints only secret names, never values. The workflow mode is a static
review check that the release pipeline keeps the policy wired end to end.
"""

import argparse
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

STABLE_TAG = re.compile(r"^v\d+\.\d+\.\d+$")
PREVIEW_TAG = re.compile(r"^v\d+\.\d+\.\d+-preview\.\d+$")

REQUIRED_CREDENTIALS = {
    "APPLE_CERTIFICATE": "macOS Developer ID certificate (base64 .p12)",
    "APPLE_CERTIFICATE_PASSWORD": "macOS certificate password",
    "APPLE_ID": "Apple notarization account",
    "APPLE_TEAM_ID": "Apple notarization team",
    "APPLE_APP_SPECIFIC_PASSWORD": "Apple notarization app-specific password",
    "WINDOWS_CERTIFICATE": "Windows Authenticode certificate (base64 .pfx)",
    "WINDOWS_CERTIFICATE_PASSWORD": "Windows Authenticode certificate password",
    "UPDATE_SIGNING_KEY": "update.json signing private key",
    "ANDROID_KEYSTORE": "Android release keystore",
    "ANDROID_KEYSTORE_PASSWORD": "Android release keystore password",
    "ANDROID_KEY_ALIAS": "Android release key alias",
}

WORKFLOW_MARKERS = [
    "signing-policy:",
    "tools/check-release-signing-policy.py credentials",
    "WINDOWS_CERTIFICATE: ${{ secrets.WINDOWS_CERTIFICATE }}",
    "WINDOWS_CERTIFICATE_PASSWORD: ${{ secrets.WINDOWS_CERTIFICATE_PASSWORD }}",
    "tools/sign-windows.ps1",
    "Require signed macOS packages for tags",
    "Require signed Android packages for tags",
]

ACTION_MARKERS = [
    "UPDATE_SIGNING_KEY is required for release publication",
]

SIGN_SCRIPT_MARKERS = [
    "signtool.exe",
    "/fd SHA256",
    "/td SHA256",
    "sign",
    "verify",
]


def channel_of(tag: str):
    if STABLE_TAG.fullmatch(tag):
        return "stable"
    if PREVIEW_TAG.fullmatch(tag):
        return "preview"
    return None


def missing_credentials(env: dict[str, str]) -> list[str]:
    return [name for name in REQUIRED_CREDENTIALS if not env.get(name, "").strip()]


def check_credentials(tag: str, ref_type: str, env: dict[str, str]) -> int:
    if ref_type != "tag":
        print(f"release signing policy: ref type {ref_type!r} is not tag publication; unsigned dry-run/local packages remain allowed")
        return 0
    channel = channel_of(tag)
    if channel is None:
        print(f"error: {tag} is not a release tag (expected vX.Y.Z or vX.Y.Z-preview.N)", file=sys.stderr)
        return 2
    missing = missing_credentials(env)
    if missing:
        print(f"error: {channel} tag publication is fail-closed; missing required signing credentials:", file=sys.stderr)
        for name in missing:
            print(f"  - {name}: {REQUIRED_CREDENTIALS[name]}", file=sys.stderr)
        print("Only secret names were printed. Provision the repository secrets or do not publish the tag.", file=sys.stderr)
        return 1
    print(f"release signing policy: {channel} tag {tag} has all required signing credential names")
    return 0


def check_yaml_syntax(path: Path, errors: list[str]) -> None:
    if not path.exists():
        return
    try:
        import yaml
    except ImportError:
        yaml = None
    if yaml is not None:
        try:
            yaml.safe_load(path.read_text(encoding="utf-8"))
        except yaml.YAMLError as error:
            errors.append(f"{path}: YAML syntax error: {error}")
        return

    ruby = shutil.which("ruby")
    if ruby is None:
        errors.append(f"{path}: PyYAML or Ruby/Psych is required for workflow syntax validation")
        return
    result = subprocess.run(
        [ruby, "-e", 'require "yaml"; YAML.load_file(ARGV[0])', str(path)],
        capture_output=True,
        text=True,
    )
    if result.returncode != 0:
        detail = result.stderr.strip().splitlines()[0] if result.stderr.strip() else "unknown parser error"
        errors.append(f"{path}: YAML syntax error: {detail}")


def require_markers(path: Path, markers: list[str], errors: list[str]) -> str:
    if not path.exists():
        errors.append(f"missing file: {path}")
        return ""
    text = path.read_text(encoding="utf-8")
    for marker in markers:
        if marker not in text:
            errors.append(f"{path}: missing marker {marker!r}")
    return text


def check_workflow(root: Path) -> int:
    errors: list[str] = []
    workflow_path = root / ".github/workflows/release.yml"
    action_path = root / ".github/actions/publish-release/action.yml"
    workflow = require_markers(workflow_path, WORKFLOW_MARKERS, errors)
    require_markers(action_path, ACTION_MARKERS, errors)
    require_markers(root / "tools/sign-windows.ps1", SIGN_SCRIPT_MARKERS, errors)
    check_yaml_syntax(workflow_path, errors)
    check_yaml_syntax(action_path, errors)
    if workflow.count("needs: [version, signing-policy]") < 4:
        errors.append(".github/workflows/release.yml: every platform job must need the signing-policy gate")
    if errors:
        for error in errors:
            print(f"error: {error}", file=sys.stderr)
        return 1
    print("release signing policy: workflow static checks passed")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    credentials = commands.add_parser("credentials", help="verify required credential names for a tag publication")
    credentials.add_argument("--tag", required=True)
    credentials.add_argument("--ref-type", default=os.environ.get("GITHUB_REF_TYPE", "tag"))
    workflow = commands.add_parser("workflow", help="statically verify the release workflow keeps the policy wired")
    workflow.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[1])
    args = parser.parse_args()

    if args.command == "credentials":
        return check_credentials(args.tag, args.ref_type, os.environ)
    return check_workflow(args.root)


if __name__ == "__main__":
    raise SystemExit(main())
