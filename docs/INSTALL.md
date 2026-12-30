# Install a site server

New here? [Getting started](GETTING-STARTED.md) goes through a first installation step by step.

## Requirements

| | |
|---|---|
| Linux | With systemd, x64 or Arm64. Tested on Ubuntu 24.04. The `.rpm` is built but has not been tested |
| Windows | Windows 10, 11 or Server, x64 or Arm64 |
| Memory | 4 GB recommended |
| Database | PostgreSQL 15 or later, and a login that can create a database |
| Disk | The content folder holds every uploaded file and a copy in the content library. Plan twice the size of your images and software |
| Name | A DNS name or fixed IP address that clients can reach |

The database login, if PostgreSQL is on a Linux server:

    sudo -u postgres createuser --createdb --pwprompt opensite

## Download

Packages are under **Releases** on GitHub. Compare the checksum before you install:

    sha256sum --check --ignore-missing SHA256SUMS

The Windows programs are **not signed**, so Windows shows a warning about an unknown publisher. Compare the checksum with `Get-FileHash`.
See the [code signing policy](CODE-SIGNING.md). You can also [build the packages yourself](DEVELOPMENT.md).

## Install

**Ubuntu/Debian:** `sudo apt install ./opensite-server_<version>_amd64.deb`
**Red Hat family:** `sudo dnf install ./opensite-server-<version>-1.x86_64.rpm`
**Windows:** run `OpenSiteServerSetup.exe`. It lists what it changes and asks first. Then it installs a service, allows its ports through
Windows Firewall on domain and private networks, and opens the wizard. For scripts: `OpenSiteServerSetup.exe install --quiet`, as administrator.

Then open `https://<server>:8643/`. The browser warns about the certificate because the site issues its own.
Enter the setup code from `/var/lib/opensite/setup-token.txt` or `C:\ProgramData\OpenSite\setup-token.txt` and follow the wizard.

`OpenSiteConsole.exe` is the console as a Windows program. It needs no installation; every function is also in the browser.

## Ports

| Port | From | For |
|---|---|---|
| TCP 8643 | Consoles, agents, distribution points | Everything except network boot |
| TCP 8644 | Computers | Content from a separate distribution point |
| UDP 67, 69, 4011 and TCP 8646 | Computers that start from the network | Only if network boot is switched on |

On Linux, open them yourself if a firewall is on, for example `sudo ufw allow 8643/tcp`.

Do not put a proxy that ends the encryption in front of port 8643. Agents and distribution points prove who they are with certificates, which such a proxy would remove.
Do not make the server reachable from the internet.

## Your own certificate

Put it in the data folder as `pki/custom.pfx` with no password and restart the service. It is used for the console; agents keep using the site's own.

## Unattended setup

`opensite-server setup --answer-file answers.json` (use `-` to read from standard input):

    { "siteCode": "LAB", "siteName": "My lab", "hostName": "site01.lab.local", "contentPath": "/var/lib/opensite/content",
      "database": { "host": "localhost", "port": 5432, "name": "opensite", "user": "opensite", "password": "..." },
      "admin": { "userName": "admin", "password": "at least 12 characters" } }

## Commands

On Windows the program is `C:\Program Files\OpenSite\opensite-server.exe`, run from an administrator prompt.

| Command | Purpose |
|---|---|
| `opensite-server version` | Installed version |
| `opensite-server fingerprint` | Certificate fingerprint, to compare when the desktop console first connects |
| `opensite-server reset-password <user>` | Gives a locked-out administrator a temporary password |
| `opensite-server reset-console-access` | Allows the console from web browsers and all addresses again |
| `opensite-server backup <file>`, `check-backup <file>`, `restore <file>` | See [Running a site](ADMIN.md) |
| `opensite-server uninstall` | Windows only. Settings and database are kept |

## Remove

`sudo apt remove opensite-server` or `sudo dnf remove opensite-server`; on Windows the command above. Remove [agents](DEVICES.md#install-the-agent) and [distribution points](CONTENT.md) first, because they do not notice.
`OpenSiteConsole.exe` is one file: delete it.
The data folder and the database stay. Delete them yourself if you no longer need them.

Next: the [checklist for real use](ADMIN.md#before-you-rely-on-it).
