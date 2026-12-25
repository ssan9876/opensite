#!/bin/bash
# Runs variants side by side, each in a private network namespace.
cp "$(dirname "$(readlink -f "$0")")"/* /lab/
PE="/lab/pe/Program Files/Windows Kits/10/Assessment and Deployment Kit/Windows Preinstallation Environment/amd64"
[ -d /lab/www-stock ] || { cp -r /lab/www /lab/www-stock; rm /lab/www-stock/{os,boot}.wim; cp "$PE/en-us/winpe.wim" /lab/www-stock/boot.wim; }
T=${T:-420}
v(){ # name cpus env...
  n=$1; c=$2; shift 2
  env MEM=3072 SMP=$c "$@" unshare -n -m bash -c "mkdir -p /run/netns; mount -t tmpfs t /run/netns; bash /lab/run.sh $n sb $T" >/lab/$n.out 2>&1 &
  ( sleep $((T-90)); timeout 75 python3 /lab/whospins.py /lab/runs/$n/mon 40 $c >/lab/$n.who 2>&1 ) &
}
v stock 4 CPU=Skylake-Client-v4 WWW=/lab/www-stock
v one 1 CPU=Skylake-Client-v4
v old 2 CPU=Nehalem
wait
for n in stock one old; do echo "=== $n"; cat /lab/$n.who; grep ENGINE /lab/runs/$n/server.log | tail -5; grep -aoE "vendor class: .*" /lab/runs/$n/dhcp.log | sort | uniq -c
 cp $(ls /lab/runs/$n/*.png | tail -1) ${LAB_OUT:?set LAB_OUT to a work folder}/ab-$n.png; done
