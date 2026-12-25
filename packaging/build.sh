#!/bin/bash
# Builds the console and self-contained server and desktop programs into artifacts/. Works on Windows (Git Bash) and Linux.
# usage: packaging/build.sh [rid...]   default: win-x64 win-arm64 linux-x64 linux-arm64
set -e
cd "$(dirname "$0")/.."
R=("$@"); [ ${#R[@]} -gt 0 ] || R=(win-x64 win-arm64 linux-x64 linux-arm64)
(cd src/console && npm ci --silent && npm run build)
for r in "${R[@]}"; do
  rm -rf "artifacts/$r"
  dotnet publish src/OpenSite.Server -c Release -r "$r" -o "artifacts/$r" --nologo -v q
  case $r in win-*)
    mv "artifacts/$r/opensite-server.exe" "artifacts/$r/OpenSiteServerSetup.exe"
    dotnet publish src/OpenSite.Desktop -c Release -r "$r" -o "artifacts/$r" --nologo -v q ;;
  esac
  rm -f "artifacts/$r"/*.pdb "artifacts/$r"/*.xml "artifacts/$r"/web.config "artifacts/$r"/*.json
done
