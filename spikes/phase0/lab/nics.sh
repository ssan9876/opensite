#!/bin/bash
cp "$(dirname "$(readlink -f "$0")")"/* /lab/
bash /lab/prepare.sh ${LAB_OUT:?set LAB_OUT to a work folder}/engine-out/engine.exe >/dev/null
for n in e1000e e1000 rtl8139; do
  env MEM=3072 SMP=4 NIC=$n unshare -n -m bash -c "mkdir -p /run/netns; mount -t tmpfs t /run/netns; bash /lab/run.sh nic-$n sb ${T:-420}" >/lab/nic-$n.out 2>&1 &
done; wait
for n in e1000e e1000 rtl8139; do echo "=== $n"; grep elapsed /lab/nic-$n.out; grep -a ENGINE -A1 /lab/runs/nic-$n/server.log | tail -45; grep -aoE "vendor class: .*" /lab/runs/nic-$n/dhcp.log | sort | uniq -c
 cp $(ls /lab/runs/nic-$n/*.png | tail -1) ${LAB_OUT:?set LAB_OUT to a work folder}/nic-$n.png; done
