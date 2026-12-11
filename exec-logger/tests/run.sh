#!/usr/bin/env bash
# Runs the drift report tests (Python 3) and the logger writer tests (.NET 8 SDK). NOT a NinjaTrader compile.
set -euo pipefail
cd "$(dirname "$0")"
python3 -W ignore -m unittest discover -s . -p "test_*.py"
D=${DOTNET:-dotnet}; O=$(mktemp -d)
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
"$D" build writer/WriterTests.csproj -o "$O/bin" -p:BaseIntermediateOutputPath="$O/obj/" 2>&1 | grep -E "error|warning|Warning\(s\)|Error\(s\)" | sed 's/ \[\/.*//' | sort -u || true
"$D" "$O/bin/WriterTests.dll"
