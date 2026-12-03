#!/usr/bin/env bash
# Runs Octopus.App.Tests in several short-lived processes instead of one.
#
# A single process leaks MainWindow/ShellView instances across tests, so every TestApp.Fresh() call gets slower
# until the run effectively stalls (hours on CI). Splitting the classes round-robin over N processes bounds the
# leak per process. Every chunk runs even when an earlier one fails; the exit code is non-zero if any chunk failed.
#
# Usage: tools/run-app-tests.sh [-c Release] [-n 8] [--no-build]
set -uo pipefail

config=Release
chunks=8
build=1
while [[ $# -gt 0 ]]; do
    case "$1" in
        -c) config="$2"; shift 2 ;;
        -n) chunks="$2"; shift 2 ;;
        --no-build) build=0; shift ;;
        *) echo "unknown argument: $1" >&2; exit 2 ;;
    esac
done

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
project="$root/tests/Octopus.App.Tests"
if [[ $build -eq 1 ]]; then
    dotnet build "$project" -c "$config" --nologo -v q || exit 1
fi

exe="$project/bin/$config/net10.0/Octopus.App.Tests"
[[ -f "$exe" || -f "$exe.exe" ]] || { echo "test host not found: $exe" >&2; exit 1; }

# while-read instead of mapfile: macOS ships bash 3.2.
classes=()
while IFS= read -r line; do classes+=("$line"); done < <("$exe" -list classes | grep -E '^Octopus\.App\.Tests\.' | tr -d '\r' | sort)
echo "${#classes[@]} test classes in $chunks processes"

failed=0
for ((chunk = 0; chunk < chunks; chunk++)); do
    args=()
    for ((i = chunk; i < ${#classes[@]}; i += chunks)); do
        args+=(-class "${classes[$i]}")
    done
    [[ ${#args[@]} -eq 0 ]] && continue
    echo "::group::App tests chunk $((chunk + 1))/$chunks ($(( ${#args[@]} / 2 )) classes)"
    if ! "$exe" -noColor -longRunning 120 "${args[@]}"; then
        echo "chunk $((chunk + 1)) FAILED"
        failed=1
    fi
    echo "::endgroup::"
done

exit $failed
