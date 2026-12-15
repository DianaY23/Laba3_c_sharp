#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
for f in "$ROOT"/.run-pids/*.pid; do
  [[ -f "$f" ]] || continue
  pid="$(cat "$f")"
  kill "$pid" 2>/dev/null || true
  rm -f "$f"
done
echo "Локальные вычислительные сервисы остановлены."
