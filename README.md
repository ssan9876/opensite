# OpenSite (working name)

SCCM-style management for Windows PCs: site server on Windows or Linux, a familiar console, distribution points,
imaging and task sequences. Early development; see [PLAN.md](PLAN.md). Not affiliated with Microsoft.

**Working now (Phases 1 to 4):** installers, setup wizard, web and Windows desktop console, security roles, audit log;
Windows agent (x64 and Arm64), hardware and software inventory, device collections, Active Directory discovery and sign-in;
content library, Windows and Linux distribution points, boundary groups; applications, packages, deployments,
maintenance windows and Software Center. Imaging and task sequences are not built yet.

- [Install guide](docs/INSTALL.md)
- [Agents, collections and Active Directory](docs/DEVICES.md)
- [Content and distribution points](docs/CONTENT.md)
- [Applications and deployments](docs/SOFTWARE.md)
- Build: .NET 10 SDK and Node 24, then `bash packaging/build.sh`. Linux packages: `packaging/linux/package.sh`.
- Test: `dotnet test` (needs PostgreSQL; set `OPENSITE_TEST_DB=host;port;user;password`, login with CREATEDB),
  then `cd tests/e2e && npm ci && ./run-local.sh <work folder>` for the browser test (`DB` uses the same format).
  Optional: `tests/lab/samba-ad.sh start` makes a throwaway Active Directory domain. Then set `OPENSITE_TEST_AD` to the command that runs
  `samba-ad.sh cli` for `dotnet test`, and `AD=1` and `AGENT=<path to opensite-agent exe>` for the browser test.
  `tests/lab/linux-site.sh` and `tests/lab/fake-winrm.py` provide servers to install distribution points on; see `tests/e2e/distribution.mjs`.
