#!/bin/bash
# Builds the console and self-contained server and desktop programs into artifacts/. Works on Windows (Git Bash) and Linux.
# usage: packaging/build.sh [rid...]   default: win-x64 win-arm64 linux-x64 linux-arm64
set -e
cd "$(dirname "$0")/.."
R=("$@"); [ ${#R[@]} -gt 0 ] || R=(win-x64 win-arm64 linux-x64 linux-arm64)
(cd src/console && npm ci --silent && npm run build)
# The agents and distribution points go inside every server build, because the server hands them out
rm -rf src/OpenSite.Agent/center; dotnet build src/OpenSite.SoftwareCenter -c Release -o artifacts/center --nologo -v q
mkdir -p src/OpenSite.Agent/center; mv artifacts/center/OpenSiteSoftwareCenter.exe src/OpenSite.Agent/center/; rm -rf artifacts/center
rm -rf src/OpenSite.Server/agent; mkdir -p src/OpenSite.Server/agent
for a in x64 arm64; do
  dotnet publish src/OpenSite.Agent -c Release -r "win-$a" -o "artifacts/agent-$a" --nologo -v q
  mv "artifacts/agent-$a/opensite-agent.exe" "src/OpenSite.Server/agent/opensite-agent-$a.exe"; rm -rf "artifacts/agent-$a"
done
for a in win-x64 win-arm64 linux-x64 linux-arm64; do
  dotnet publish src/OpenSite.DistributionPoint -c Release -r $a -o "artifacts/dp-$a" --nologo -v q
  case $a in win-*) x=.exe ;; *) x= ;; esac
  mv "artifacts/dp-$a/opensite-dp$x" "src/OpenSite.Server/agent/opensite-dp-$a$x"; rm -rf "artifacts/dp-$a"
done
for r in "${R[@]}"; do
  rm -rf "artifacts/$r"
  dotnet publish src/OpenSite.Server -c Release -r "$r" -o "artifacts/$r" --nologo -v q
  case $r in win-*)
    mv "artifacts/$r/opensite-server.exe" "artifacts/$r/OpenSiteServerSetup.exe"
    dotnet publish src/OpenSite.Desktop -c Release -r "$r" -o "artifacts/$r" --nologo -v q ;;
  esac
  rm -f "artifacts/$r"/*.pdb "artifacts/$r"/*.xml "artifacts/$r"/web.config "artifacts/$r"/*.json
done
