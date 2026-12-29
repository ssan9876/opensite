#!/bin/bash
# Installs a blank computer from the network, from PXE to a managed device with applications, using this build's own PXE service.
# Everything runs in a private network namespace of the lab distro, so no DHCP or PXE answer can reach a real network. Run as root.
# usage: osd.sh <name> <sb|nosb> <seconds> <opensite-server binary> [dp binary]      with a DP, that one does the PXE part
# MODE=capture: the network card has no driver in Windows PE; the computer gets it from driver packages, goes back into Windows PE at the end and is captured.
#   Then the captured image is installed on the same computer.
#   Needs /lab/virtio/drivers with NetKVM, viostor and vioscsi from https://github.com/virtio-win (not part of this project).
# MEDIA=cd or MEDIA=usb: starts from boot media made by the site instead of the network. It stays in, before the disk.
# MODE=again: when the computer is managed, a second deployment starts from its Windows and installs it once more, without network boot.
# MODE=windows ISO=<file>: installs the real Windows from this ISO file (x64) instead of the stand-in. Slow; allow many hours.
# RESUME=1: starts the computer, site and distribution point of the last run again, from the disk, and waits until the agent checks in with inventory.
# SNAP=1: keeps the disk, firmware settings and database as they were before the second and third start, as <name>/start2 and start3.
# FROM=<folder>: with RESUME=1, goes on from such a copy, in the middle of the task sequence.
# Otherwise the "operating system" is Windows PE applied to the disk, with a script that stands in for Windows Setup.
H=$(dirname "$(readlink -f "$0")")
if [ -z "$OSD_INSIDE" ]; then
  rm -f /run/osd-pg.sock; socat UNIX-LISTEN:/run/osd-pg.sock,fork TCP:localhost:5441 & P=$!
  OSD_INSIDE=1 unshare -n -m bash "$(readlink -f "$0")" "$@"; R=$?
  kill $P; rm -f /run/osd-pg.sock; exit $R
fi
export MODE MEDIA; [ "$MODE" = capture ] && CARD=virtio-net-pci || CARD=e1000e
N=$1; O=/lab/runs/$N; W=/lab/osd; [ -n "$RESUME" ] || rm -rf $O $W; mkdir -p $O $W/content/source /run/netns; mount -t tmpfs t /run/netns
trap 'kill $(jobs -p) 2>/dev/null; pkill -f "file=$O/disk.qcow2"; sleep 1; pkill -f "^$W/" ' EXIT
ip link set lo up
socat TCP-LISTEN:5441,fork,reuseaddr,bind=127.0.0.1 UNIX-CONNECT:/run/osd-pg.sock &
ip link add br77 type bridge && ip addr add 10.77.0.1/24 dev br77 && ip link set br77 up
ip tuntap add tap77 mode tap && ip link set tap77 master br77 up
other() { ip netns add $1; ip link add v$1 type veth peer name p$1; ip link set v$1 master br77 up; ip link set p$1 netns $1; ip netns exec $1 ip addr add $2/24 dev p$1; ip netns exec $1 ip link set p$1 up; ip netns exec $1 ip link set lo up; }
# The network's ordinary DHCP and DNS server, which knows nothing about us except the name of the site server
other dhcp 10.77.0.2
ip netns exec dhcp dnsmasq -d -C /dev/null --no-resolv --no-hosts --address=/site.lab.test/10.77.0.1 --address=/dp.lab.test/10.77.0.3 --interface=pdhcp --dhcp-range=10.77.0.100,10.77.0.150,1h --log-dhcp >$O/dhcp.log 2>&1 &
mkdir -p /etc/netns; printf 'nameserver 10.77.0.2\n' >$W/resolv.conf; mount --bind $W/resolv.conf /etc/resolv.conf

export OPENSITE_DATA=$W/data OPENSITE_PORT=8653 DOTNET_BUNDLE_EXTRACT_BASE_DIR=$W/x PGPASSWORD=lab-only-password
if [ -z "$RESUME" ]; then
PE="/lab/pe/Program Files/Windows Kits/10/Assessment and Deployment Kit/Windows Preinstallation Environment/amd64/en-us/winpe.wim"
cp "$PE" $W/content/source/winpe.wim
[ "$MODE" = capture ] && { cp -r /lab/virtio/drivers $W/content/source/virtio; find $W/content/source/virtio -name "*.pdb" -delete; }
[ "$MODE" = windows ] && { cp "$ISO" $W/content/source/windows.iso || exit 1; }
# The stand-in: on every start it does what Windows Setup would do with our answer file, because this system forgets its registry
printf '[LaunchApps]\r\ncmd.exe, /k %%SystemRoot%%\\System32\\fakesetup.cmd\r\n' >$W/winpeshl.ini
sed 's/$/\r/' >$W/fakesetup.cmd <<'X'
@echo off
title Stand-in for Windows Setup
wpeinit
drvload %SystemRoot%\INF\net1ix64.inf
for /f "delims=" %%i in ('dir /b /s %SystemRoot%\System32\DriverStore\FileRepository\netkvm.inf') do drvload "%%i"
wpeutil InitializeNetwork
wpeutil WaitForNetwork
reg add HKLM\SYSTEM\Setup /v SystemSetupInProgress /t REG_DWORD /d 0 /f
reg add HKLM\SYSTEM\Setup /v OOBEInProgress /t REG_DWORD /d 0 /f
"%SystemDrive%\Program Files\OpenSite Agent\opensite-agent.exe" osd-register
net start OpenSiteAgent
X
cp "$PE" $W/content/source/standin.wim
printf 'add %s /Windows/System32/winpeshl.ini\nadd %s /Windows/System32/fakesetup.cmd\n' $W/winpeshl.ini $W/fakesetup.cmd | wimlib-imagex update $W/content/source/standin.wim 1 >/dev/null

cp "$4" $W/opensite-server; chmod 755 $W/opensite-server
psql -qh localhost -p 5441 -U opensite_test postgres -c 'drop database if exists osdlab with (force)'
echo '{"siteCode":"LAB","siteName":"Lab","hostName":"site.lab.test","contentPath":"'$W'/content","database":{"host":"localhost","port":5441,"name":"osdlab","user":"opensite_test","password":"lab-only-password"},"admin":{"userName":"admin","password":"correct horse battery 9"}}' | $W/opensite-server setup --answer-file - || exit 1
fi
if [ -n "$FROM" ]; then
  [ "$FROM" = $O ] || cp -r --sparse=always $FROM/disk.qcow2 $FROM/vars.fd $([ -d $FROM/tpm ] && echo $FROM/tpm) $O/
  psql -qh localhost -p 5441 -U opensite_test postgres -c 'drop database if exists osdlab with (force)' -c 'create database osdlab'
  psql -qh localhost -p 5441 -U opensite_test osdlab -v ON_ERROR_STOP=1 -f $FROM/db.sql >/dev/null || exit 1
fi
$W/opensite-server run >$O/server.log 2>&1 &
[ -n "$5" ] && { other dp 10.77.0.3; cp "$5" $W/opensite-dp; chmod 755 $W/opensite-dp; }
if [ -n "$RESUME" ]; then
  DISKBOOT=1 NETBOOT=2
  [ -n "$5" ] && OPENSITE_DP_DATA=$W/dp DOTNET_BUNDLE_EXTRACT_BASE_DIR=$W/x2 ip netns exec dp $W/opensite-dp run >$O/dp.log 2>&1 &
else
O_DIR=$O python3 -I $H/osd.py prepare "$5" || { tail -20 $O/server.log; exit 1; }
fi

if [ $2 = sb ]; then C=OVMF_CODE_4M.ms.fd V=OVMF_VARS_4M.ms.fd; else C=OVMF_CODE_4M.fd V=OVMF_VARS_4M.fd; fi
case $MEDIA in
  cd) M="-drive if=none,id=m,file=$W/media.iso,format=raw,readonly=on,media=cdrom -device ide-cd,drive=m,bus=ide.1,bootindex=1" ;;
  usb) M="-drive if=none,id=m,file=$W/media.iso,format=raw,snapshot=on -device qemu-xhci -device usb-storage,drive=m,bootindex=1" ;;
  *) M= BOOTNET=,bootindex=${NETBOOT:-1} ;;
esac
[ -n "$RESUME" ] || { cp /usr/share/OVMF/$V $O/vars.fd; qemu-img create -q -f qcow2 $O/disk.qcow2 ${DISK:-40G}; }
start() { # the emulator ends at every restart, so that the disk can be copied
  for ((n = 1; ; n++)); do
    [ -n "$SNAP" ] && { [ $n = 2 ] || [ $n = 3 ]; } && { mkdir -p $O/start$n; cp -r --sparse=always $O/disk.qcow2 $O/vars.fd $([ -n "$TPM" ] && echo $O/tpm) $O/start$n/; pg_dump -h localhost -p 5441 -U opensite_test osdlab >$O/start$n/db.sql; }
    machine || break
  done
}
machine() {
[ -n "$TPM" ] && { mkdir -p $O/tpm; swtpm socket --tpm2 --tpmstate dir=$O/tpm --ctrl type=unixio,path=$O/tpm.sock --terminate --daemon; T="-chardev socket,id=tpm,path=$O/tpm.sock -tpmdev emulator,id=t,chardev=tpm -device tpm-crb,tpmdev=t"; }
qemu-system-x86_64 -action reboot=shutdown -machine q35,smm=on -global driver=cfi.pflash01,property=secure,value=on -accel tcg,thread=multi -cpu Nehalem -smp ${SMP:-6} -m ${MEM:-4096} \
 -uuid 4c414230-0000-4000-8000-000000000001 -smbios type=1,manufacturer=Lab,product=Blank,serial=LAB0001,uuid=4c414230-0000-4000-8000-000000000001 \
 -drive if=pflash,format=raw,unit=0,readonly=on,file=/usr/share/OVMF/$C -drive if=pflash,format=raw,unit=1,file=$O/vars.fd \
 -drive if=none,id=d,file=$O/disk.qcow2,cache=unsafe -device ide-hd,drive=d,bus=ide.0,bootindex=${DISKBOOT:-2} \
 $T $M -netdev tap,id=n,ifname=tap77,script=no,downscript=no -device $CARD,netdev=n,mac=52:54:00:12:34:56$BOOTNET \
 -display none -vga std -serial file:$O/serial.log -monitor unix:$O/mon,server,nowait >>$O/qemu.log 2>&1
}
start & Q=$!
( while kill -0 $Q 2>/dev/null; do sleep 15; echo "screendump $O/s.ppm" | socat - unix-connect:$O/mon >/dev/null 2>&1; sleep 1; [ -s $O/s.ppm ] && pnmtopng $O/s.ppm >$O/$(date +%H%M%S).png 2>/dev/null; done ) &
O_DIR=$O python3 -I $H/osd.py $([ -n "$RESUME" ] && [ -z "$FROM" ] && echo resume || echo watch) $3 $Q; R=$?
echo "--- server log"; grep -v "^ *$" $O/server.log | tail -${LINES_LOG:-15}; [ -f $O/dp.log ] && { echo "--- dp log"; tail -12 $O/dp.log; }
exit $R
