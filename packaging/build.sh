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
# Open source programs for starting computers from the network, unchanged and signed by their makers (see docs/THIRD-PARTY.md)
D=artifacts/download; mkdir -p $D
fetch() { # url sha256
  local f=$D/${2:0:16}-${1##*/}
  echo "$2 *$f" | sha256sum -c --status 2>/dev/null || { curl -fsSL -o "$f" "$1"; echo "$2 *$f" | sha256sum -c --quiet; }
  FILE=$f
}
fetch https://github.com/ipxe/ipxe/releases/download/v2.0.0/ipxeboot.tar.gz 01a526d4cc791fc30362259c609d6c506cc64a7bdff51b9a5eb788354e17eee1
tar -xzf "$FILE" -C $D ipxeboot/x86_64-sb/ipxe.efi
mv $D/ipxeboot/x86_64-sb/ipxe.efi src/OpenSite.Server/agent/; rm -rf $D/ipxeboot
# The shim in that archive has only Microsoft's 2011 signature. This one also has the 2023 signature, which newer PCs may insist on.
fetch https://github.com/ipxe/shim/releases/download/ipxe-16.1/ipxe-shimx64.efi 5eecca2780bd49c900565e124516a1bd666ec5e012825f34991b6ba1ef2fa6cf
cp "$FILE" src/OpenSite.Server/agent/ipxe-shim.efi
fetch https://github.com/ipxe/wimboot/releases/download/v2.9.0/wimboot 5f067ccdc4d084d5bf77b6c853bd0f8402dfc2b4cd1b103d358993ae97fae8e3
cp "$FILE" src/OpenSite.Server/agent/wimboot
for r in "${R[@]}"; do
  rm -rf "artifacts/$r"
  dotnet publish src/OpenSite.Server -c Release -r "$r" -o "artifacts/$r" --nologo -v q
  case $r in win-*)
    mv "artifacts/$r/opensite-server.exe" "artifacts/$r/OpenSiteServerSetup.exe"
    dotnet publish src/OpenSite.Desktop -c Release -r "$r" -o "artifacts/$r" --nologo -v q ;;
  esac
  rm -f "artifacts/$r"/*.pdb "artifacts/$r"/*.xml "artifacts/$r"/web.config "artifacts/$r"/*.json
done
