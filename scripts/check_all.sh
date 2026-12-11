#!/usr/bin/env bash
# Runs every check in the repository. Needs a .NET 8 SDK, Python 3 and PowerShell 7 (pwsh). Writes nothing into the repo.
set -euo pipefail
cd "$(dirname "$0")/.."
python3 scripts/scan_private.py
bash prop-risk-guard/tests/run.sh
bash exec-logger/tests/run.sh
pwsh -NoProfile -File naked-position-watchdog/tests/Test-Watchdog.ps1
echo "ALL CHECKS PASSED"
