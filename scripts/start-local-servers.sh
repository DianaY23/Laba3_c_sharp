#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
command -v dotnet >/dev/null || { echo "Не найден .NET SDK 8. Установи .NET 8 SDK."; exit 1; }
dotnet build PackingIslandSolution.sln
mkdir -p .run-logs .run-pids
for port in 5260 5261; do
  if [[ -f ".run-pids/$port.pid" ]] && kill -0 "$(cat ".run-pids/$port.pid")" 2>/dev/null; then
    echo "Сервис на порту $port уже запущен"; continue
  fi
  (dotnet run --project PackingApp.ComputeService/PackingApp.ComputeService.csproj --no-build -- --urls "http://0.0.0.0:$port" >".run-logs/$port.log" 2>&1) &
  echo $! > ".run-pids/$port.pid"
  echo "Запускаю compute service: http://localhost:$port"
done
echo "Логи: $ROOT/.run-logs/"
echo "Проверь: curl http://localhost:5260/api/packing/ping"
