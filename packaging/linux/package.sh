#!/bin/bash
# Builds .deb and .rpm from artifacts/linux-*. Needs dpkg-deb and rpmbuild.
# usage: packaging/linux/package.sh <output folder>
set -e
OUT=$(realpath -m "${1:-artifacts/packages}"); cd "$(dirname "$0")/../.."; mkdir -p "$OUT"
H=packaging/linux; V=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' Directory.Build.props)
for a in x64:amd64:x86_64 arm64:arm64:aarch64; do
  IFS=: read -r rid deb rpm <<<"$a"; [ -f "artifacts/linux-$rid/opensite-server" ] || continue
  T=$(mktemp -d); chmod 755 "$T"
  install -Dm755 "artifacts/linux-$rid/opensite-server" "$T/usr/lib/opensite/opensite-server"
  install -Dm755 $H/opensite-server "$T/usr/bin/opensite-server"
  install -Dm644 $H/opensite-server.service "$T/usr/lib/systemd/system/opensite-server.service"
  cp -r "$T" "$T.rpm"
  mkdir "$T/DEBIAN"
  cat > "$T/DEBIAN/control" <<X
Package: opensite-server
Version: $V
Architecture: $deb
Maintainer: OpenSite project
Section: admin
Priority: optional
Depends: libc6, libgcc-s1, libstdc++6, libssl3t64 | libssl3, passwd, util-linux
Recommends: postgresql (>= 15)
Description: OpenSite site server and management point
 Endpoint management: devices, software and Windows deployment.
X
  { echo '#!/bin/sh'; echo 'set -e'; echo '[ "$1" = configure ] || exit 0'; cat $H/after-install.sh; } > "$T/DEBIAN/postinst"
  printf '#!/bin/sh\nset -e\nif [ "$1" = remove ] && [ -d /run/systemd/system ]; then systemctl disable --now opensite-server.service >/dev/null 2>&1 || true; fi\n' > "$T/DEBIAN/prerm"
  printf '#!/bin/sh\nset -e\n[ -d /run/systemd/system ] && systemctl daemon-reload || true\nif [ "$1" = purge ] && [ -d /var/lib/opensite ]; then echo "Site data was kept in /var/lib/opensite. Delete it by hand if you no longer need it."; fi\n' > "$T/DEBIAN/postrm"
  chmod 755 "$T/DEBIAN"/{postinst,prerm,postrm}
  dpkg-deb --root-owner-group --build "$T" "$OUT/opensite-server_${V}_$deb.deb" >/dev/null
  S=$(mktemp -d)
  { cat <<X
Name: opensite-server
Version: $V
Release: 1
Summary: OpenSite site server and management point
License: Unlicensed-prerelease
AutoReqProv: no
Requires: glibc, libgcc, libstdc++, openssl-libs, shadow-utils, util-linux
Recommends: postgresql-server
%define _build_id_links none
%define __strip /bin/true
%define debug_package %{nil}
%description
Endpoint management: devices, software and Windows deployment.
%install
cp -a $T.rpm/. %{buildroot}/
%files
/usr/lib/opensite/opensite-server
/usr/bin/opensite-server
/usr/lib/systemd/system/opensite-server.service
%post
X
    cat $H/after-install.sh
    printf '%%preun\nif [ "$1" = 0 ] && [ -d /run/systemd/system ]; then systemctl disable --now opensite-server.service >/dev/null 2>&1 || true; fi\n'
  } > "$S/o.spec"
  rpmbuild -bb --quiet --target "$rpm" --define "_topdir $S" "$S/o.spec" 2>&1 | grep -iE '^error' || true
  cp "$S/RPMS/$rpm/"*.rpm "$OUT/"; rm -rf "$T" "$T.rpm" "$S"
done
ls -l "$OUT"
