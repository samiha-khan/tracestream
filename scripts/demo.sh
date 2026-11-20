#!/usr/bin/env bash
# Starts the data-collection server and streams one plan from a client for a few seconds.
# Build first:  dotnet build -c Release
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet src/Edc.Server/bin/Release/net8.0/Edc.Server.dll --port 5080 --design decoupled &
SERVER_PID=$!
trap 'kill $SERVER_PID 2>/dev/null || true' EXIT
sleep 2

echo
echo '$ Edc.Bench watch --rate 10 --sensors temperature,pressure'
dotnet src/Edc.Bench/bin/Release/net8.0/Edc.Bench.dll watch \
  --address http://127.0.0.1:5080 --rate 10 --sensors temperature,pressure --seconds 5
