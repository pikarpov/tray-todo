#!/usr/bin/env bash
# Build Tray Todo from WSL with the Windows .NET SDK and install it to
# %LOCALAPPDATA%\Programs\TrayTodo, then (re)start it.
#
#   scripts/build.sh            build + install + launch
#   scripts/build.sh --no-run   build + install only
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
project="$root/src/TrayTodo"
dotnet="/mnt/c/Program Files/dotnet/dotnet.exe"

winvar() { (cd /mnt/c && cmd.exe /c "echo %$1%" 2>/dev/null | tr -d '\r'); }
localappdata_win="$(winvar LOCALAPPDATA)"
temp_win="$(winvar TEMP)"

stage="$(wslpath "$temp_win")/tray-todo-build"
dist_win="$localappdata_win\\Programs\\TrayTodo"

if ! (cd /mnt/c && "$dotnet" --list-sdks 2>/dev/null | grep -q .); then
  echo "No .NET SDK found on Windows. Install it with:  winget.exe install Microsoft.DotNet.SDK.10" >&2
  exit 1
fi

# dotnet.exe is unreliable on \\wsl$ paths, so build from a Windows-side copy.
mkdir -p "$stage"
rsync -a --delete --exclude bin --exclude obj "$project/" "$stage/src/"

# The running exe locks the file we're about to overwrite.
taskkill.exe /IM TrayTodo.exe /F >/dev/null 2>&1 || true

cd "$stage/src"
"$dotnet" publish TrayTodo.csproj -nologo -c Release -r win-x64 --self-contained false \
  -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=none -o "$dist_win"

echo "Installed: $dist_win\\TrayTodo.exe"

if [[ "${1:-}" != "--no-run" ]]; then
  # Detach fully: a GUI child that inherits our stdout pipe would keep this script from returning.
  (cd /mnt/c && powershell.exe -NoProfile -Command "Start-Process -FilePath '$dist_win\\TrayTodo.exe'" </dev/null >/dev/null 2>&1)
  echo "Started."
fi
