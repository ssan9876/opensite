#!/bin/bash
# Checks after packaging/build.sh that every Windows program of ours names the same product and version. Code signing requires it. Needs "strings" (binutils).
set -e
cd "$(dirname "$0")/.."
V=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props); bad=0; n=0
# The .NET program template has its own details further ahead in the file. Ours come last, and are what Windows shows.
of() { strings -el "$1" | grep -x -A1 "$2" | tail -1; }
for f in artifacts/win-*/*.exe src/OpenSite.Server/agent/*.exe src/OpenSite.Agent/center/*.exe; do
  p=$(of "$f" ProductName) v=$(of "$f" ProductVersion); n=$((n + 1)); echo "$f: $p $v"
  [ "$p" = OpenSite ] && [ "$v" = "$V" ] || { echo "  expected: OpenSite $V"; bad=1; }
done
[ $n -ge 9 ] || { echo "Only $n programs found, expected 9"; bad=1; }
exit $bad
