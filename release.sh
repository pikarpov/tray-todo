#!/usr/bin/env bash
# Build both release exes (from WSL, with the Windows .NET SDK) into ./release/:
#   TrayTodo.exe             framework-dependent, needs the .NET 10 Desktop Runtime
#   TrayTodo-standalone.exe  self-contained, runs anywhere
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
dotnet="/mnt/c/Program Files/dotnet/dotnet.exe"
temp_win="$(cd /mnt/c && cmd.exe /c 'echo %TEMP%' 2>/dev/null | tr -d '\r')"
stage="$(wslpath "$temp_win")/tray-todo-build"

mkdir -p "$stage" "$here/release"
rsync -a --delete --exclude bin --exclude obj --exclude .git --exclude release "$here/" "$stage/src/"
cd "$stage/src"

pub() { "$dotnet" publish TrayTodo.csproj -nologo -c Release -r win-x64 -p:PublishSingleFile=true -p:DebugType=none "$@"; }
pub --self-contained false -o "$temp_win\\tray-todo-build\\rel-fd"
pub --self-contained true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
    -o "$temp_win\\tray-todo-build\\rel-sc"

cp "$stage/rel-fd/TrayTodo.exe" "$here/release/TrayTodo.exe"
cp "$stage/rel-sc/TrayTodo.exe" "$here/release/TrayTodo-standalone.exe"
(cd "$here/release" && sha256sum TrayTodo.exe TrayTodo-standalone.exe > SHA256SUMS.txt && ls -la && cat SHA256SUMS.txt)
