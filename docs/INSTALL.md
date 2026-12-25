# Install a site server

You need PostgreSQL 15 or later, on this server or another one, and a login that can create a database:

    sudo -u postgres psql -c "create role opensite login createdb password 'choose-a-password'"

**Ubuntu/Debian:** `sudo apt install ./opensite-server_<version>_amd64.deb`
**Red Hat family:** `sudo dnf install ./opensite-server-<version>-1.x86_64.rpm`
**Windows:** run `OpenSiteServerSetup.exe`. It installs a service, allows TCP 8643 through Windows Firewall on domain
and private networks, and opens the wizard.

Then open `https://<server>:8643/`. The browser warns about the certificate because the site issues its own.
Enter the setup code from `/var/lib/opensite/setup-token.txt` or `C:\ProgramData\OpenSite\setup-token.txt` and follow the wizard.

## Unattended setup

`opensite-server setup --answer-file answers.json` (use `-` to read from standard input):

    { "siteCode": "LAB", "siteName": "My lab", "hostName": "site01.lab.local", "contentPath": "/var/lib/opensite/content",
      "database": { "host": "localhost", "port": 5432, "name": "opensite", "user": "opensite", "password": "..." },
      "admin": { "userName": "admin", "password": "at least 12 characters" } }

## Commands

On Windows the program is `C:\Program Files\OpenSite\opensite-server.exe`, run from an administrator prompt.

| Command | Purpose |
|---|---|
| `opensite-server fingerprint` | Certificate fingerprint, to compare when the desktop console first connects |
| `opensite-server reset-password <user>` | Gives a locked-out administrator a temporary password |
| `opensite-server uninstall` | Windows only. Settings and database are kept |

To use your own certificate, put it in the data folder as `pki/custom.pfx` with no password and restart the service.
Back up the data folder and the database together. The data folder holds the site's certificate authority.
