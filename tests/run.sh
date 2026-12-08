#!/usr/bin/env bash
# Runs the in-game integration test: builds the mod and the test harness, starts a throwaway
# Vintage Story server with both loaded, and prints the report the harness writes before it stops the server.
#
# Usage: tests/run.sh            (set VINTAGE_STORY if the game is not at the platform default)
# Exit code: 0 if every check passed.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
game="${VINTAGE_STORY:-/Applications/Vintage Story.app}"
work="$(mktemp -d "${TMPDIR:-/tmp}/trapdoorladders-test.XXXXXX")"
report="$work/trapdoorladders-test-report.txt"

dotnet build "$root/trapdoorladders.csproj" -c Release -v quiet -nologo
dotnet build "$root/tests/TrapdoorLadders.Tests.csproj" -c Release -v quiet -nologo

mkdir -p "$work/Mods"
cp -R "$root/bin/Release" "$work/Mods/trapdoorladders"
cp -R "$root/tests/bin/Release" "$work/Mods/trapdoorladderstests"

echo "Starting test server (data folder: $work)..."
(cd "$game" && ./VintagestoryServer --dataPath "$work" --port 42499) > "$work/server-console.log" 2>&1 &
server=$!
trap 'kill $server 2>/dev/null || true' EXIT

for _ in $(seq 1 600); do
    kill -0 "$server" 2>/dev/null || break
    sleep 1
done

if [[ ! -f "$report" ]]; then
    echo "No report was written. Server log: $work/Logs/server-main.log" >&2
    exit 2
fi

cat "$report"
grep -q '^RESULT: PASS$' "$report"
