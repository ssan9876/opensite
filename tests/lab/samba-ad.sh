#!/bin/bash
# Throwaway Active Directory domain for tests: LDAP only, loopback only. Run as root inside the lab distro.
# usage: samba-ad.sh start|stop|cli <samba-tool arguments>
D=/lab/samba; C=$D/etc/smb.conf; P='Lab-only-Passw0rd'
case $1 in
start)
  if ! command -v samba >/dev/null; then
    printf '#!/bin/sh\nexit 101\n' > /usr/sbin/policy-rc.d; chmod +x /usr/sbin/policy-rc.d   # do not start any service
    DEBIAN_FRONTEND=noninteractive apt-get install -yq samba samba-ad-dc winbind >/dev/null 2>&1; rm /usr/sbin/policy-rc.d
    systemctl disable smbd nmbd winbind samba-ad-dc >/dev/null 2>&1
  fi
  ss -ltn | grep -qE '127.0.0.1:(389|636) ' && { echo already running; exit 0; }
  if [ ! -f $C ]; then
    mkdir -p $D
    samba-tool domain provision --targetdir=$D --realm=LAB.TEST --domain=LABTEST --adminpass="$P" --server-role=dc --dns-backend=NONE --option='interfaces=lo' --option='bind interfaces only=yes' >/tmp/prov.log 2>&1 || { tail -5 /tmp/prov.log; exit 1; }
    sed -i 's/^\[global\]/[global]\n\tserver services = ldap\n\tinterfaces = lo\n\tbind interfaces only = yes/' $C
    T="samba-tool"; s="-s $C"
    $T ou create OU=Lab $s >/dev/null; $T ou create OU=PCs,OU=Lab $s >/dev/null; $T ou create OU=Staff,OU=Lab $s >/dev/null
    $T user create svc-opensite "$P" $s >/dev/null
    $T user create alice "$P" --given-name=Alice --surname=Example --mail-address=alice@lab.test --department=IT --userou=OU=Staff,OU=Lab $s >/dev/null
    $T user create bob "$P" --given-name=Bob --surname=Example --userou=OU=Staff,OU=Lab $s >/dev/null
    $T computer create LABPC01 --computerou=OU=PCs,OU=Lab --description='Front desk' $s >/dev/null
    $T computer create LABPC02 --computerou=OU=PCs,OU=Lab $s >/dev/null
    $T group add 'Kiosk PCs' $s >/dev/null; $T group addmembers 'Kiosk PCs' 'LABPC01$' $s >/dev/null
  fi
  samba -D -s $C; for i in $(seq 20); do ss -ltn | grep -q ':636 ' && break; sleep 0.5; done; ss -ltnp | grep -E ':(389|636) ' ;;
stop) [ -f $D/run/samba.pid ] && kill $(cat $D/run/samba.pid) || pkill -f "samba -D -s $C" ;;
cli) shift; samba-tool "$@" -s $C ;;
esac
