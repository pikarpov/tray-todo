#!/usr/bin/env bash
# Build both release exes (from WSL, with the Windows .NET SDK) into <repo>/release/:
#   TrayTodo.exe             framework-dependent, needs the .NET 10 Desktop Runtime
#   TrayTodo-standalone.exe  self-contained, runs anywhere
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
project="$root/src/TrayTodo"
dotnet="/mnt/c/Program Files/dotnet/dotnet.exe"
temp_win="$(cd /mnt/c && cmd.exe /c 'echo %TEMP%' 2>/dev/null | tr -d '\r')"
stage="$(wslpath "$temp_win")/tray-todo-build"

mkdir -p "$stage" "$root/release"
rsync -a --delete --exclude bin --exclude obj "$project/" "$stage/src/"
cd "$stage/src"

pub() { "$dotnet" publish TrayTodo.csproj -nologo -c Release -r win-x64 -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=none "$@"; }
pub --self-contained false -o "$temp_win\\tray-todo-build\\rel-fd"
pub --self-contained true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
    -o "$temp_win\\tray-todo-build\\rel-sc"

cp "$stage/rel-fd/TrayTodo.exe" "$root/release/TrayTodo.exe"
cp "$stage/rel-sc/TrayTodo.exe" "$root/release/TrayTodo-standalone.exe"
(cd "$root/release" && sha256sum TrayTodo.exe TrayTodo-standalone.exe > SHA256SUMS.txt && ls -la && cat SHA256SUMS.txt)
