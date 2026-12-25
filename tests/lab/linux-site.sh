#!/bin/bash
# Test machines for distribution points, inside the lab distro. Run as root.
# usage: linux-site.sh prepare | site <opensite-server binary> <port> | stop | cleanup
W=/lab/site
case $1 in
prepare)
  if ! command -v sshd >/dev/null; then
    printf '#!/bin/sh\nexit 101\n' > /usr/sbin/policy-rc.d; chmod +x /usr/sbin/policy-rc.d   # do not start any service
    DEBIAN_FRONTEND=noninteractive apt-get install -yq openssh-server python3-venv >/dev/null 2>&1; rm /usr/sbin/policy-rc.d
    systemctl disable ssh ssh.socket >/dev/null 2>&1
  fi
  id dpadmin >/dev/null 2>&1 || { useradd -m -s /bin/bash -G sudo dpadmin; echo 'dpadmin:Lab-only-Passw0rd' | chpasswd; }
  [ -d /lab/winrm ] || { python3 -m venv /lab/winrm; /lab/winrm/bin/pip -q install pyspnego pywinrm; }
  mkdir -p /run/sshd; pgrep -f 'sshd.*2222' >/dev/null || /usr/sbin/sshd -p 2222 -o ListenAddress=127.0.0.1
  echo 'LAB:winadmin:Lab-only-Passw0rd' > /lab/winrm/users ;;
site)
  $0 stop; rm -rf $W; mkdir -p $W; cp "$2" $W/opensite-server; chmod 755 $W/opensite-server
  OPENSITE_DATA=$W/data OPENSITE_PORT=$3 DOTNET_BUNDLE_EXTRACT_BASE_DIR=$W/x setsid nohup $W/opensite-server run > $W/server.log 2>&1 < /dev/null & echo $! > /run/opensite-lab-site.pid
  for i in $(seq 60); do [ -s $W/data/setup-token.txt ] && curl -sk https://localhost:$3/api/setup/state >/dev/null && break; sleep 0.5; done
  cat $W/data/setup-token.txt ;;
stop) [ -f /run/opensite-lab-site.pid ] && kill $(cat /run/opensite-lab-site.pid) 2>/dev/null; rm -f /run/opensite-lab-site.pid; true ;;
cleanup) $0 stop; pkill -f 'sshd -p 2222'; pkill -f fake-winrm.py; [ -x /usr/local/bin/opensite-dp ] && /usr/local/bin/opensite-dp uninstall --delete-content; rm -rf $W /var/lib/opensite-dp; true ;;
esac
