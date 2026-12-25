#!/bin/bash
# usage: prepare.sh <engine.exe>. Builds the boot image with wimlib only, on Linux.
set -e
PE="/lab/pe/Program Files/Windows Kits/10/Assessment and Deployment Kit/Windows Preinstallation Environment/amd64"
rm -rf /lab/www /lab/tftp; mkdir -p /lab/www /lab/tftp
cp "$PE/en-us/winpe.wim" /lab/www/boot.wim
printf '[LaunchApps]\r\n%%SYSTEMDRIVE%%\\Windows\\System32\\wpeinit.exe\r\n%%SYSTEMDRIVE%%\\OpenSite\\engine.exe\r\n%%SYSTEMDRIVE%%\\Windows\\System32\\cmd.exe\r\n' > /lab/winpeshl.ini
cp "$1" /lab/engine.exe
wimlib-imagex update /lab/www/boot.wim 1 >/dev/null <<X
add /lab/engine.exe /OpenSite/engine.exe
add /lab/winpeshl.ini /Windows/System32/winpeshl.ini
X
ln /lab/www/boot.wim /lab/www/os.wim
cp "$PE/Media/Boot/BCD" /lab/www/BCD
wimlib-imagex extract /lab/www/boot.wim 1 /Windows/Boot/DVD/EFI/boot.sdi --dest-dir=/lab/www --no-acls >/dev/null
cp /lab/dl/wimboot /lab/www/
echo opensite-lab-wipe-ok > /lab/www/token
cp /lab/ipxe/ipxeboot/x86_64-sb/*.efi /lab/tftp/
cat > /lab/tftp/autoexec.ipxe <<X
#!ipxe
dhcp
kernel http://10.77.0.1:8080/wimboot
initrd http://10.77.0.1:8080/BCD BCD
initrd http://10.77.0.1:8080/boot.sdi boot.sdi
initrd http://10.77.0.1:8080/boot.wim boot.wim
boot
X
ls -la /lab/www /lab/tftp
