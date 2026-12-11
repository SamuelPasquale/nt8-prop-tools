#!/usr/bin/env bash
# Type-checks src/ and samples/ against NtStub.cs (C# 7.3) and runs the guard tests. Needs a .NET 8 SDK and Python 3.
# This is NOT a NinjaTrader compile. Build output goes to a temp folder; nothing is written into the repo.
set -euo pipefail
cd "$(dirname "$0")"
python3 ../tools/gate_check.py --selftest
python3 ../tools/gate_check.py | tail -1
python3 test_settings_edit.py
D=${DOTNET:-dotnet}; O=$(mktemp -d)
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$D" build GuardTests.csproj -o "$O/bin" -p:BaseIntermediateOutputPath="$O/obj/" 2>&1 | grep -E "error|warning|Warning\(s\)|Error\(s\)" | sed 's/ \[\/.*//' | sort -u || true
"$D" "$O/bin/GuardTests.dll"
