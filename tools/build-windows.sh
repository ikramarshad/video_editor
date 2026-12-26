#!/usr/bin/env bash
# Builds VideoEditor.exe (Windows x64, self-contained, single file) on Linux.
# On Windows just run:  dotnet publish app -c Release -r win-x64
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
sdkdir="$(dirname "$(dotnet --list-sdks | tail -1 | sed -E 's/^([^ ]+) \[(.*)\]$/\2\/\1/')")/$(dotnet --list-sdks | tail -1 | cut -d' ' -f1)/Sdks/Microsoft.NET.Sdk.WindowsDesktop"
if [ ! -d "$sdkdir" ]; then
  sudo_cmd=""; [ "$(id -u)" != 0 ] && sudo_cmd=sudo
  $sudo_cmd mkdir -p "$sdkdir"
  $sudo_cmd cp -r "$here/tools/windowsdesktop-sdk-stub/." "$sdkdir/"
fi
cd "$here/app"
dotnet publish -c Release -r win-x64 --self-contained \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableWindowsTargeting=true \
  -o "$here/dist" "$@"
ls -la "$here/dist"
