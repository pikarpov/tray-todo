#!/usr/bin/env bash
# Run the unit tests (from WSL, with the Windows .NET SDK).
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dotnet="/mnt/c/Program Files/dotnet/dotnet.exe"
temp_win="$(cd /mnt/c && cmd.exe /c 'echo %TEMP%' 2>/dev/null | tr -d '\r')"
stage="$(wslpath "$temp_win")/tray-todo-test"

# dotnet.exe is unreliable on \\wsl$ paths, so test from a Windows-side copy.
mkdir -p "$stage"
rsync -a --delete --exclude bin --exclude obj --exclude .git --exclude release "$root/" "$stage/repo/"
cd "$stage/repo"
"$dotnet" test tests/TrayTodo.Tests -nologo "$@"
