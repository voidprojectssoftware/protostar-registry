#!/usr/bin/env bash
# Writes deploy/compose/compose.yaml, the Compose file for a registry on somebody's own server, from the AppHost
# (src/Protostar.Registry.AppHost/ComposeFile.cs, ADR 0019). Run it after changing that, and commit the result.
#
#   scripts/compose-file.sh           write the file
#   scripts/compose-file.sh --check   change nothing, and fail when the committed file is not what the AppHost publishes (CI)
#
# Needs the .NET SDK. Extra arguments go to `dotnet run`, for example --no-build -c Release.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
file="$root/deploy/compose/compose.yaml"
check=""
if [[ "${1:-}" == --check ]]; then check=1; shift; fi

out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT
# What `aspire publish` runs, without needing the Aspire CLI.
if ! dotnet run "$@" --no-launch-profile --project "$root/src/Protostar.Registry.AppHost" -- \
    --operation publish --step publish --output-path "$out" >"$out/log" 2>&1; then
  cat "$out/log" >&2
  exit 1
fi
[[ -s "$out/compose.yaml" ]] || { cat "$out/log" >&2; echo "The AppHost published no compose.yaml." >&2; exit 1; }

if [[ -n "$check" ]]; then
  if ! diff -u "$file" "$out/compose.yaml"; then
    echo "deploy/compose/compose.yaml is not what the AppHost publishes. Run scripts/compose-file.sh and commit the result." >&2
    exit 1
  fi
  echo "deploy/compose/compose.yaml is what the AppHost publishes."
else
  cp "$out/compose.yaml" "$file"
  echo "Wrote $file"
fi
