# Build, test and release

## Build

You need the .NET 10 SDK, Node 24 and Bash (Git Bash on Windows). All packages can be built on Windows or Linux:

    bash packaging/build.sh                 # all platforms, into artifacts/
    bash packaging/build.sh linux-x64       # one platform
    bash packaging/linux/package.sh         # .deb and .rpm; needs dpkg-deb and rpmbuild

The build downloads iPXE and wimboot from their makers and checks their SHA-256; see [third-party software](THIRD-PARTY.md).

For daily work: `npm ci && npm run build` in `src/console`, then `dotnet build src/OpenSite.Server`. The console is built into the server, so build it first.
Run a server with its own data folder and port:

    OPENSITE_DATA=/tmp/opensite OPENSITE_PORT=8653 dotnet run --project src/OpenSite.Server -- run

## Test

| Test | Command | Needs |
|---|---|---|
| Server, protocol and rules | `dotnet test tests/OpenSite.Server.Tests` | PostgreSQL. Set `OPENSITE_TEST_DB=host;port;user;password` to a login that can create databases |
| Console in a real browser | `cd tests/e2e && npm ci && ./run-local.sh <work folder>` | The same, in `DB`. Edge, or `CHANNEL=chrome` |
| Console layout and lists | `node tests/e2e/layout.mjs`, `node tests/e2e/lists.mjs` | Only a browser |
| Active Directory | `tests/lab/samba-ad.sh start` | Linux. Then set `OPENSITE_TEST_AD` to the command that runs `samba-ad.sh cli`, and for the browser test `AD=1` and `AGENT=<opensite-agent.exe>` |
| Remote installation | `tests/lab/linux-site.sh`, `tests/lab/fake-winrm.py` | See `tests/e2e/distribution.mjs` |
| Installing a virtual PC | `tests/lab/osd.sh` | Linux, QEMU, wimtools and Windows PE from the Windows ADK. Its first lines name the modes |
| Load | `dotnet run --project tests/load -c Release` | A **test site**. See [Size](ADMIN.md#size) |

GitHub runs the first three for every pull request. The others need a lab.

## Change the database

Add a new numbered script to `src/OpenSite.Server/Sql`. Never change one that was released: sites run each script once.

## Release

1. Set the version in `Directory.Build.props` and describe the changes in `CHANGELOG.md`.
2. Merge, then push a tag: `git tag v0.11.0 && git push origin v0.11.0`.
3. The release workflow builds everything, adds `SHA256SUMS` and makes a **draft** release. Test its packages, then publish it on GitHub.

Never add Windows, Windows PE, ADK files, product keys or your own site's data. `.gitignore` covers the usual file types.
