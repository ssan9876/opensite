getent passwd opensite >/dev/null || useradd --system --user-group --home-dir /var/lib/opensite --no-create-home --shell /usr/sbin/nologin opensite
if [ -d /run/systemd/system ]; then
  systemctl daemon-reload
  systemctl enable opensite-server.service >/dev/null 2>&1
  systemctl restart opensite-server.service
fi
if [ ! -f /var/lib/opensite/server.json ]; then
  echo "OpenSite is installed. Finish setup in a browser: https://$(hostname):8643/"
  echo "Get the setup code with: sudo cat /var/lib/opensite/setup-token.txt"
fi
