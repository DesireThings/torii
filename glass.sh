#!/usr/bin/env bash
# Torii glass dev loop: buildea + mata el cliente viejo + relanza. Corré esto desde Git Bash:
#   ./glass.sh
# (o desde cualquier lado: bash /c/Users/megablackito/Favorites/toriiserverlocal/toriirefresh/glass.sh)
set -e
ROOT="/c/Users/megablackito/Favorites/toriiserverlocal/toriirefresh"
BIN="$ROOT/osu.Desktop/bin/Debug/net10.0"

echo "== matando cliente viejo =="
# mata cualquier dotnet que este corriendo torii.dll (asi se libera el .dll para buildear)
powershell.exe -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { \$_.CommandLine -like '*torii.dll*' } | ForEach-Object { Stop-Process -Id \$_.ProcessId -Force -ErrorAction SilentlyContinue }" >/dev/null 2>&1 || true
sleep 1.5

echo "== buildeando (osu.Desktop) =="
cd "$ROOT"
dotnet build osu.Desktop/osu.Desktop.csproj -c Debug -v minimal --nologo 2>&1 | tail -3

echo "== lanzando =="
cd "$BIN"
TORII_API_URL="https://torii.local" TORII_WEB_URL="https://web.torii.local" \
  nohup dotnet torii.dll > /tmp/glass-run.log 2>&1 &
echo "lanzado (pid $!). Log: /tmp/glass-run.log"
echo "Esperá ~15-20s a que abra. Si querés ver que arranco bien: tail -f /tmp/glass-run.log"
