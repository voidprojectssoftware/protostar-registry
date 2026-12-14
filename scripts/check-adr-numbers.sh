#!/usr/bin/env bash
# Fails when two decision records share a number. Two orchestrators once reserved the same
# number at the same time and both merged (ADR 0009, 2026-12-14); review did not catch it.
set -euo pipefail
dir="docs/architecture/decisions"
dupes=$(ls "$dir" | grep -oE '^[0-9]{4}' | sort | uniq -d)
if [ -n "$dupes" ]; then
  for n in $dupes; do echo "Duplicate ADR number $n:"; ls "$dir" | grep "^$n-" | sed 's/^/  /'; done
  echo "Renumber the later one to the next free number and fix its references."
  exit 1
fi
echo "ADR numbers are unique ($(ls "$dir" | grep -cE '^[0-9]{4}-') records)."
