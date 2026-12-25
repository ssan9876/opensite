#!/bin/bash
# usage: run.sh <name> <sb|nosb> <timeout-seconds>
# Isolated bridge; ordinary DHCP in its own namespace, our boot service answers as proxyDHCP only.
ip link set lo up; mkdir -p /run/netns; N=$1; O=/lab/runs/$N; rm -rf $O; mkdir -p $O
trap 'kill $(jobs -p) 2>/dev/null; ip link del br77 2>/dev/null; ip netns del dhcp77 2>/dev/null; ip link del tap77 2>/dev/null' EXIT
ip link add br77 type bridge && ip addr add 10.77.0.1/24 dev br77 && ip link set br77 up
ip tuntap add tap77 mode tap && ip link set tap77 master br77 up
ip netns add dhcp77; ip link add v77 type veth peer name v77p; ip link set v77 master br77 up
ip link set v77p netns dhcp77; ip netns exec dhcp77 ip addr add 10.77.0.2/24 dev v77p; ip netns exec dhcp77 ip link set v77p up
ip netns exec dhcp77 dnsmasq -d -C /dev/null --port=0 --interface=v77p --dhcp-range=10.77.0.100,10.77.0.150,1h --log-dhcp >$O/dhcp.log 2>&1 &
dnsmasq -d -C /dev/null --port=0 --interface=br77 --bind-interfaces --dhcp-range=10.77.0.0,proxy --enable-tftp --tftp-root=/lab/tftp \
  --pxe-service=X86-64_EFI,OpenSite,ipxe-shim.efi --pxe-service=BC_EFI,OpenSite,ipxe-shim.efi --log-dhcp >$O/proxy.log 2>&1 &
python3 /lab/server.py ${WWW:-/lab/www} >$O/server.log 2>&1 &
if [ $2 = sb ]; then C=OVMF_CODE_4M.ms.fd V=OVMF_VARS_4M.ms.fd; else C=OVMF_CODE_4M.fd V=OVMF_VARS_4M.fd; fi
cp /usr/share/OVMF/$V $O/vars.fd; qemu-img create -q -f qcow2 $O/disk.qcow2 40G
qemu-system-x86_64 -machine q35,smm=on -global driver=cfi.pflash01,property=secure,value=on -accel tcg,thread=multi -cpu ${CPU:-Nehalem} -smp ${SMP:-4} -m ${MEM:-4096} \
 -drive if=pflash,format=raw,unit=0,readonly=on,file=/usr/share/OVMF/$C -drive if=pflash,format=raw,unit=1,file=$O/vars.fd \
 -drive if=none,id=d,file=$O/disk.qcow2,cache=unsafe -device ide-hd,drive=d,bus=ide.0,bootindex=1 \
 -netdev tap,id=n,ifname=tap77,script=no,downscript=no -device ${NIC:-e1000e},netdev=n,bootindex=2 \
 -display none -vga std -serial file:$O/serial.log -monitor unix:$O/mon,server,nowait >$O/qemu.log 2>&1 &
Q=$!; T0=$SECONDS; i=0
while kill -0 $Q 2>/dev/null && [ $((SECONDS-T0)) -lt $3 ]; do
  sleep 15; i=$((i+1))
  echo "screendump $O/s.ppm" | socat - unix-connect:$O/mon >/dev/null 2>&1; sleep 1
  [ -s $O/s.ppm ] && pnmtopng $O/s.ppm >$O/$(printf %04d $((SECONDS-T0))).png 2>/dev/null
  [ $((i%8)) = 0 ] && { echo "== $((SECONDS-T0))s" >>$O/regs.log; printf "info registers -a\n" | socat -t2 - unix-connect:$O/mon 2>/dev/null | grep -aE "CPU#|RIP|CR0" >>$O/regs.log; }
  grep -q 'SPIKE COMPLETE\|FAILED' $O/server.log && { sleep 20; break; }
done
echo "elapsed $((SECONDS-T0))s"; cat $O/qemu.log | head; tail -4 $O/serial.log | strings | tail -4; grep -v ' HTTP ' $O/server.log | tail -40; grep HTTP $O/server.log | tail -8; ls $O/*.png | tail -3
