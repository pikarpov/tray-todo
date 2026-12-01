#!/usr/bin/env bash
# Build both release downloads (from WSL, with the Windows .NET SDK) into <repo>/release/:
#   TrayTodo.exe             framework-dependent, needs the .NET 10 Desktop Runtime
#   TrayTodo-standalone.zip  self-contained TrayTodo.exe, runs anywhere
#
# The standalone exe is deliberately NOT single-file-compressed: compressed assemblies are unpacked
# into private memory (measured 104 MB private vs 33 MB uncompressed). Zipping it instead gives an
# even smaller download.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
project="$root/src/TrayTodo"
dotnet="/mnt/c/Program Files/dotnet/dotnet.exe"
temp_win="$(cd /mnt/c && cmd.exe /c 'echo %TEMP%' 2>/dev/null | tr -d '\r')"
stage="$(wslpath "$temp_win")/tray-todo-build"

mkdir -p "$stage" "$root/release"
rsync -a --delete --exclude bin --exclude obj "$project/" "$stage/src/"
rm -rf "$stage/src/bin" "$stage/src/obj"   # releases always build from scratch
cd "$stage/src"

pub() { "$dotnet" publish TrayTodo.csproj -nologo -c Release -r win-x64 -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=none "$@"; }
pub --self-contained false -o "$temp_win\\tray-todo-build\\rel-fd"
pub --self-contained true -p:IncludeNativeLibrariesForSelfExtract=true \
    -o "$temp_win\\tray-todo-build\\rel-sc"

cp "$stage/rel-fd/TrayTodo.exe" "$root/release/TrayTodo.exe"
rm -f "$root/release/TrayTodo-standalone.exe" "$root/release/TrayTodo-standalone.zip"
(cd "$stage/rel-sc" && zip -q -9 "$root/release/TrayTodo-standalone.zip" TrayTodo.exe)
(cd "$root/release" && sha256sum TrayTodo.exe TrayTodo-standalone.zip > SHA256SUMS.txt && ls -la && cat SHA256SUMS.txt)
