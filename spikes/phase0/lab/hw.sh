#!/bin/bash
cp "$(dirname "$(readlink -f "$0")")"/* /lab/
W=${LAB_OUT:?set LAB_OUT to a work folder}
bash /lab/prepare.sh $W/engine-out/engine.exe >/dev/null
v(){ n=$1; s=$2; shift 2; env MEM=3072 "$@" unshare -n -m bash -c "mkdir -p /run/netns; mount -t tmpfs t /run/netns; bash /lab/run.sh $n $s ${T:-270}" >/lab/$n.out 2>&1 & }
[ "$SKIPSTOCK" ] || v hw-stock sb WWW=/lab/www-stock
v hw-log sb
wait
for n in hw-stock hw-log; do grep -aoE "vendor class: .*" /lab/runs/$n/dhcp.log | sort | uniq -c; echo "== $n"; grep -a ENGINE /lab/runs/$n/server.log | tail; f=$(ls -S /lab/runs/$n/*.png | head -1); echo $f; cp $f $W/$n.png; done
cd /lab/runs/hw-log; rm -f /tmp/g*.ppm; i=100; for f in $(md5sum *.png | awk '!s[$1]++{print $2}' | tail -n +7); do [ $(stat -c%s $f) -gt 9000 ] && pngtopnm $f | pamcut -left 50 -top 50 -width 1000 -height 540 >/tmp/g$i.ppm; i=$((i+1)); done; pnmcat -tb $(ls /tmp/g*.ppm | head -9) | pnmtopng >$W/hw-seq.png; ls /tmp/g*.ppm | wc -l
