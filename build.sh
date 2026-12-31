#!/usr/bin/env bash
# Runs the tests, then cross-compiles self-contained Windows executables into dist/.
set -euo pipefail
cd "$(dirname "$0")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

dotnet test -v q

for rid in win-x64 win-arm64; do
  dotnet publish src/CloudInit.Cli -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none \
    -o "dist/$rid" -v q
  cp packaging/install.ps1 "dist/$rid/"
  # The answer file names the CPU architecture of the image it is used on.
  arch=amd64; [ "$rid" = win-arm64 ] && arch=arm64
  sed "s/processorArchitecture=\"amd64\"/processorArchitecture=\"$arch\"/g" packaging/Unattend.xml > "dist/$rid/Unattend.xml"
  echo "built dist/$rid/cloud-init.exe"
done
