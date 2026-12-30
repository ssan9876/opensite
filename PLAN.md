# Development log

The original plan of OpenSite, and what was built and tested in each version. To use OpenSite, start with the [README](README.md).

Working name: **OpenSite** (placeholder; rename any time before Phase 1).
Status, 2026-12-27: Phases 1 to 7 built; see the status sections below. A real Windows 11 was installed in the emulated lab. **Real hardware is still to be tested**, and so is capturing a real Windows.

## 1. What we are building

| You asked for | What you get |
|---|---|
| Install on a server, Windows or Linux | One site server codebase. Windows: `setup.exe` wizard. Linux: `.deb`/`.rpm` plus the same wizard in a browser. Both run a prerequisite check first. |
| Similar GUI console | Console with the SCCM layout: workspaces bottom-left, folder tree, list view, detail tabs, ribbon, right-click menus, multi-page wizards. |
| Make DP servers and connect them | "Create Site System Server" wizard that installs a distribution point on a Windows or Linux machine, plus DP groups, content distribution status, bandwidth limits and PXE. |
| Images and task sequences | OS images, boot images, driver packages, capture, and a task sequence editor with groups, conditions, variables and a progress window on the target PC. |

**Meaning of "clone":** same concepts and workflow, original code. It will not use
Microsoft's code, icons or name, and it will not talk to real ConfigMgr clients or sites.

### Not the full product

SCCM is decades of work. v1 is the part you described, done properly:

- **v1:** site server, console, clients, collections, applications/packages, DPs, PXE, imaging, task sequences, basic inventory and reporting.
- **After v1:** software updates, compliance baselines, remote control, richer reports.
- **Not planned:** site hierarchies (CAS/secondary sites), Intune co-management, cloud management gateway, mobile devices, Linux or macOS clients and images. (Linux stays supported for the site server and DPs.)

## 2. Architecture

```
   Console (Windows app or browser)
              | HTTPS + live updates
   +----------v-------------------------------+
   | SITE SERVER (Windows service / systemd)  |
   |  API + RBAC     Policy engine            |      PostgreSQL
   |  Collections    Content library          |<---> (local or remote)
   |  Task sequences Status + inventory       |
   |  Management point (client-facing API)    |
   +------+--------------------------+--------+
          | signed content, jobs     | policy, status
   +------v------------+      +------v-----------------+
   | DP (Win or Linux) |----->| Managed PC             |
   | HTTPS content     |      |  Full OS: agent service|
   | PXE/TFTP + cache  |      |  WinPE: TS engine      |
   +-------------------+      +------------------------+
```

A small lab can run site server, database and first DP on one machine.

### Technology choices

| Part | Choice | Why |
|---|---|---|
| Server, DP, agent | C# / .NET 10 LTS | Runs as a Windows service or systemd unit from one codebase, with good access to Windows APIs for the agent |
| Database | PostgreSQL | Same on Windows and Linux, no licence or size cap |
| Console | React + TypeScript | One UI, two ways to open it: any browser, or a Windows desktop app (WebView2 host) with its own window, Start menu entry, native menus and file dialogs |
| WinPE task sequence engine | Same C# engine, published as one self-contained exe (14.8 MB) | Proven in Phase 0: runs in plain WinPE with no added components. Native (AOT) compilation is an optional later optimisation |
| Image format | WIM: `wimlib` on the server, DISM on the target | `wimlib` works on Linux; DISM is already in WinPE |
| Network boot | iPXE + wimboot, with own TFTP and proxyDHCP services | Works from either OS, no WDS dependency |

## 3. How the hard parts work

### Installation
1. Prerequisite check: OS, disk, ports, DNS name, time, PostgreSQL. Each result is pass, warning or fail with a fix.
2. Wizard: 3-character site code, site name, database, content path, certificate (generate or supply), first admin account, optional local DP.
3. Creates the schema and site signing key, then starts services.
4. The same options work from an answer file, for unattended installs. Setup also does upgrade, repair, backup/restore and uninstall.

### Distribution points
- **Add from console:** the wizard connects by WinRM (Windows) or SSH (Linux), installs the DP role and enrols it. Push credentials are encrypted and can be discarded afterwards.
- **Add by hand:** run a one-line install with a one-time enrolment token. This covers machines where remote push is blocked.
- **Content:** stored once by SHA-256 and split into chunks, so transfers resume and updates send only changed chunks. DPs verify every hash.
- **Management:** DP groups, per-DP schedule and bandwidth limit, distribute/update/remove/validate, and per-DP status.
- **Selection:** boundary groups (subnet, IP range, AD site) decide which DPs a client uses, with fallback.

### PXE boot
1. PC network-boots. The DP answers as proxyDHCP, so the existing DHCP server needs no change on the same subnet. Other subnets need an IP helper.
2. The DP asks the site server whether this MAC/SMBIOS ID is known and has a deployment. Unknown computers are supported but off by default.
3. Signed iPXE loads, then wimboot loads the boot image over HTTP. WinPE starts our engine.
4. PXE password, then the task sequence picker, or straight in if the deployment is required.

USB/ISO boot media uses the same boot image, for networks where PXE is not possible.

### Boot images on a Linux server
Adding WinPE optional components needs DISM, which needs Windows. To avoid requiring that:
- The admin supplies a base WIM, from a Windows ISO's `boot.wim` or a Windows ADK install.
- `wimlib` injects our engine, site certificate and settings, on either server OS.
- Network/storage drivers are loaded at WinPE startup with `drvload` rather than being built in.
- An optional **Windows builder** role handles PowerShell/WMI components and built-in drivers.

### OS images
- **Import** a Windows ISO or WIM; the console shows each edition, build, language and size.
- **Capture** a reference PC: sysprep, boot to WinPE, capture, upload.
- **Versions** are kept so a deployment can roll back to an earlier image.
- **Drivers** are imported from INF, tagged by manufacturer/model, and grouped into driver packages.
- Offline update servicing uses the Windows builder role.

### Task sequences
Stored as a versioned step tree. A running deployment stays on the version it started with.

Steps in v1:

| Area | Steps |
|---|---|
| General | Run Command Line, Run PowerShell*, Set Variable, Restart, Join Domain/Workgroup |
| Disk | Format and Partition (UEFI/BIOS), Enable BitLocker, Disable BitLocker |
| Images | Apply OS Image, Apply Windows Settings, Apply Network Settings, Capture OS Image, Prepare for Capture |
| Drivers | Auto Apply Drivers, Apply Driver Package |
| Software | Install Application, Install Package, Download Content |
| Setup | Setup Windows and Agent |

*In WinPE, PowerShell needs a boot image made by the Windows builder. It always works in the full OS.

- **Editor:** tree on the left, Properties and Options tabs on the right, drag to reorder, copy/paste, disable, continue on error, validation before save.
- **Conditions:** variables, WMI query, file/registry, OS version, with all/any/none groups.
- **Variables:** SCCM-style precedence (step, device, collection, built-in), with hidden values masked in logs.
- **Surviving reboots:** progress is written to disk before each step. The engine resumes in WinPE or, via a service installed by the unattend file, in the new Windows.
- **On the target:** progress window, F8 debug prompt (off by default), and logs uploaded on failure.

### Clients, collections and software
- **Agent** for Windows 10/11 and Windows Server.
- Install by console push, script, GPO or task sequence. Agents poll for policy; a live channel handles "run now" actions.
- **Collections:** direct, query, include and exclude rules, with limiting collections, maintenance windows and variables.
- **Applications:** deployment types, detection methods, requirements, dependencies, supersedence. **Packages:** simple command-line programs.
- **Deployments:** Available or Required, with schedule and deadline. End users get a small Software Center.

### Console workspaces
- **Assets and Compliance:** devices, users, collections, inventory
- **Software Library:** applications, packages, OS images, boot images, drivers, task sequences
- **Monitoring:** deployments, content status, alerts, status messages, reports
- **Administration:** site, servers and roles, DP groups, boundaries, security, accounts

## 4. Security

This system can wipe and run code as SYSTEM on every PC it manages, so these ship with the feature they protect rather than later:

- TLS everywhere after the initial network boot; each agent and DP gets its own certificate after enrolment.
- Policies and task sequences are signed by the site; clients refuse unsigned or altered ones.
- Role-based access with collection scoping, plus an audit log. AD/LDAP sign-in; MFA through an OIDC provider.
- Secrets encrypted at rest. Domain-join passwords are issued only to an authorised running deployment, never written into images or PXE files.
- **Wipe safeguards:** required OS deployments show the exact device count and need typed confirmation, can be capped by size, and are blocked on protected collections (domain controllers, servers).
- PXE itself is unauthenticated by nature. Mitigations: PXE password, unknown computers off, dedicated imaging VLAN recommended.

## 5. Build phases

Each phase ends with something you can run. Time is **my writing time only**, a rough
figure from expected output size including tests and normal rework. It excludes builds,
VM installs, imaging runs, and your testing and decisions. Those will be most of the
elapsed time; Phase 0 will measure a real imaging run so we can put a number on it.

| # | Phase | Done when | My writing time |
|---|---|---|---|
| 0 | **Risk spikes**: throwaway tests | On a VM: PXE to WinPE from a *Linux* host, our native exe runs there, applies a WIM, Windows boots, engine resumes. Repeated with Secure Boot on | ~5 min |
| 1 | **Foundation**: solution, database, auth/RBAC, setup, console shell | The same build installs from the wizard on Windows Server and Ubuntu, and you can sign in from both a browser and the Windows desktop app | ~15 min |
| 2 | **Agent and collections** | A PC enrols, shows inventory, and lands in a query-based collection | ~12 min |
| 3 | **Content and DPs** | One Windows and one Linux DP added from the console; content arrives, resumes after an interruption, and validates | ~12 min |
| 4 | **Applications and deployments** | A required app installs by its deadline from the right DP, and status shows in Monitoring | ~12 min |
| 5 | **PXE, images, task sequence engine** | A blank VM goes from PXE to domain-joined Windows with agent and an app, unattended | ~18 min |
| 6 | **Task sequence editor, drivers, capture, media** | You build that sequence in the GUI, capture an image, and deploy it from PXE and USB | ~15 min |
| 7 | **Hardening and release** | Upgrade, backup/restore, security review, simulated 1,000-client load test, admin guide | ~12 min |
| 8 | **After v1**: updates, compliance, remote control, reports | Planned separately | not estimated |

Total for v1 is roughly 1 hour 40 minutes of writing, spread over many sessions.

**Order matters:** Phase 0 comes first because PXE, WinPE and resume-after-reboot are where this
could fail. What remains of Phase 0 is a full
Windows install with unattend and resume, once the ISO is available. It does not block Phases 1 to 4.

### Phase 1 status (2026-12-24)

Built: server, setup wizard and answer file, local accounts, roles, audit log, web console, Windows desktop console,
.deb/.rpm/Windows setup packages. Default port is 8643. Code is in a private GitHub repository until the name and licence are chosen.

Still open from Phase 1:
- Windows service install (needs an administrator prompt) and Windows Server: not tested yet.
- .rpm and x64 Linux packages: built, not tested.
- Desktop console: a single exe for now, with no installer or Start menu entry.

### Phase 2 status (2026-12-25)

Built: Windows agent (x64, Arm64), enrolment with install commands, a certificate per device, signed policies, run-now requests,
inventory without WMI, Resource Explorer, device collections (direct, query, include, exclude, limiting), Active Directory
discovery of computers and users, and directory sign-in. Tested with a real agent on Windows 11 Arm64 (native and x64 emulated),
a real Samba domain, and an upgrade from Phase 1 on Ubuntu.

Still open from Phase 2:
- Installing the agent as a Windows service: needs an administrator prompt, not tested yet. Tests ran it as a normal program.
- A domain-joined PC: not tested. Discovery and sign-in through a group work with a Microsoft domain controller (Windows Server 2025) since 2026-12-27.
- Moved to Phase 3: pushing the agent from the console, which shares its remote-install code with distribution points.
- Moved to Phases 4 and 5: maintenance windows and collection variables, where deployments first use them.
- Moved to Phase 7: collection scoping of security roles, and user collections.
- Moved to Phase 7: OIDC sign-in, and automatic agent upgrades. Running the install command again upgrades an agent.
- Security roles for AD groups followed in 0.8.0. Selecting several devices at once followed in 0.9.0.

### Phase 3 status (2026-12-25)

Built: content library with versions, packages as a source of files, distribution points for Windows and Linux (x64, Arm64),
installation over SSH or Windows Remote Management or with a command, distribution point groups, boundary groups, speed limits
and transfer hours, resume, validation with repair, content status, and pushing the agent from the console.

Tested: a Linux distribution point installed over SSH as a systemd service; a Windows one running as a normal program on Windows 11 Arm64;
an update stopped halfway and resumed; damaged content found and replaced; upgrade from Phase 2 on Ubuntu.

Still open from Phase 3:
- Real Windows Remote Management and Windows Server: not tested. A stand-in (`tests/lab/fake-winrm.py`) with independent NTLM code was used.
- Installing the distribution point as a Windows service: needs an administrator prompt, not tested yet.
- Boundary groups by Active Directory site: only the rules are tested, not a domain-joined PC.
- Moved to Phase 4: agents downloading content, and programs in packages.
- Phase 7: run the Windows distribution point service with fewer rights than LocalSystem; upgrade distribution points automatically.
- The site server package grew from about 55 to 92 MB, because it carries the distribution point programs for all four platforms.

### Phase 4 status (2026-12-25)

Built: applications with deployment types, detection, requirements, dependencies and supersedence; programs in packages; available and required
deployments; maintenance windows; restarts with a countdown; Software Center; status in Monitoring.

Tested: a real agent on Windows 11 Arm64, running as a normal program, installed an application from the Windows distribution point its boundary group
pointed to, and Monitoring showed it; a failing program with its code; uninstall and install through Software Center's connection; detection rules and
commands on real files, registry keys and Windows Installer products; upgrade from Phase 3 on Ubuntu. Future deadlines, windows, retries, dependencies
and supersedence are tested with a simulated clock and computer.

Still open from Phase 4:
- Not tested: the agent installing software as a Windows service (SYSTEM), a real restart, a real .msi installation, Software Center notifications, x64 PCs.
- Moved to Phase 7: running as the signed-in user, repeating schedules, downloading before the deadline, user collections, security roles limited to collections.

### Phase 5 status (2026-12-25)

Built: network boot (PXE) on the site server and on distribution points, beside an existing DHCP server; boot and operating system images from .wim, .esd
or ISO files; task sequences made by a wizard; the engine in Windows PE and in the installed Windows; import of new computers; required and available
deployments with the safeguards of section 4; live progress and log in Monitoring. The guide is `docs/IMAGING.md`.

Tested in the emulated lab, Secure Boot on, with **Windows PE on the disk as a stand-in for Windows**: a blank computer went from PXE through partitioning,
image, restart, enrolment, an application that needs a restart and a second application in 17 minutes, without input. Also the browser
test, 86 unit and integration tests, and an upgrade from Phase 4 on Ubuntu.
The same install passed with a separate Linux distribution point doing the network boot and handing out all content.

The "done when" of this phase is **not met yet**. Still open:
- Needs the Windows ISO and the x64 PC: a real Windows image, the answer file and first-run pages, the administrator password, joining a domain, reading a real ISO, real network cards.
- Not tested: a server in another subnet with DHCP forwarding, PXE on a Windows server, a PC that trusts only Microsoft's 2023 certificate.
- Moved to Phase 6: free editing of steps, driver packages, capture, USB media, variables per device and collection, starting from a running Windows, a progress window in the installed Windows.

### Phase 6 status (2026-12-26)

Built: the full task sequence editor with groups, conditions and variables; driver packages, matched by model or by device, also for Windows PE; boot media for USB
sticks and virtual machines; capturing images, with a wizard for reference computers; starting from the installed Windows; variables per device and collection.

Tested in the emulated lab, with **Windows PE on the disk as a stand-in for Windows**:
- Network boot, Secure Boot on: a computer was installed with an application, captured, erased and installed again from the captured image, with no input except a reset
  between the two. In an earlier run without Secure Boot its network card had no driver in Windows PE, and got one from a driver package.
- Boot media made by the site, attached as a USB disk that stayed in and came first in the boot order, Secure Boot on: installed, then installed again from the
  running system without network boot, with a boot password set. This found a fault, now fixed: the computer started from the stick again instead of from its disk.
- The browser test with real Linux and Windows distribution points, 98 unit and integration tests, and an upgrade from Phase 5 on Ubuntu.

Seen once and not explained: a network boot download stopped halfway on the emulated virtio card. The firmware's watchdog restarted the computer after 5 minutes, and then it worked.
Not tested: boot media as a CD, and BitLocker suspension when starting from Windows.

The "done when" is met only with the stand-in, **not with a real Windows**. Still open, besides the open points of Phase 5:
- Needs the Windows ISO and the x64 PC: Sysprep, capturing and starting a real Windows, BitLocker, drivers of a real computer, and a real USB stick.
- Moved to Phase 7: a progress window in the installed Windows, which can only be tested there.
- Not built: WMI conditions, building images on a Windows server.

### Phase 7 status (2026-12-27)

Built: encrypted site backup and restore; agents and distribution points that upgrade themselves and go back if the new version does not run; a Windows distribution point
service with few rights; administrators limited to collections; user collections; repeating deployments; downloading before the deadline; a load test tool; the guide `docs/ADMIN.md`.

Tested:
- 118 unit and integration tests, and the browser test with real Linux and Windows distribution points.
- On Ubuntu with the .deb: upgrade from 0.6 with a distribution point; backup, removal of everything, restore on a clean installation, after which the distribution point went on working;
  a distribution point upgrading itself, and going back from a version made to fail.
- The emulated lab again, Secure Boot on: network installation through a distribution point, then a reinstallation started from the running stand-in system.
- 1,000 simulated agents (figures in the guide). This found a fault, now fixed: the site used up all connections of PostgreSQL and refused requests.
- A security review of the server, distribution point and agent by a separate AI reviewer that read the code. It found eight problems. Seven are fixed; the eighth, that a site must believe the user name a computer reports, is explained in `docs/SOFTWARE.md`. The two serious ones: an ordinary user of a managed PC could
  plant a task sequence that the agent then ran as SYSTEM, and a taken-over distribution point service could get more rights at the next installation. It is not a professional audit.

Not tested, because it needs administrator rights on an installed Windows: the agent and the Windows distribution point upgrading themselves as services, and the new account of the Windows
distribution point service. The review did not cover the desktop app, the parsers for WIM, MSI, driver and network boot data, or attacks that only overload the server.

Still open:
- Everything that needs a real Windows image.
- Sign-in through OIDC.
- Before publishing: a final name, and the points under "What publishing publicly adds".

### Software updates
WSUS only runs on Windows, so agents scan with the Windows Update API while the site controls
approvals, rings, deadlines and maintenance windows. Built in 0.9.0. A role that manages a WSUS
server is not planned; computers that are set to one use it.

## 6. Test lab

**This PC has a Snapdragon X Elite (Arm64) processor.** It can only run Arm VMs at full speed;
x64 VMs have to be emulated, which is much slower. VirtualBox on Arm Windows is
experimental and cannot run x64 guests, so it is not used.

| Need | Situation | Action |
|---|---|---|
| x64 test PC | Emulated with QEMU in a separate WSL distro, `opensite-lab` | Works: about 7 minutes for a PXE, apply small image, reboot and resume run |
| Realistic x64 imaging | Emulation is a poor fit for repeated full Windows installs | **A spare x64 PC or mini PC is strongly recommended by Phase 5** |
| .NET SDK | 10.0.405 installed | Done |
| WinPE source | ADK WinPE add-on 10.1.28000 downloaded and unpacked, not installed | Done for Phase 0 |
| Windows media | Not present | You supply Windows 11 Enterprise and Windows Server evaluation ISOs (x64) |
| Native (AOT) builds | Need Microsoft C++ build tools, not installed | Only if the self-contained build is not good enough |

All test networks are isolated inside the lab distro, so test PXE never answers your home devices.
To remove the lab completely: `wsl --unregister opensite-lab`.

Automated tests: unit tests for rules and policy, integration tests against real PostgreSQL on
Windows and Linux, browser tests for the console, and a scripted "blank VM to finished desktop" run.

## 7. Main risks

| Risk | Handling |
|---|---|
| **WinPE licensing.** A Microsoft Q&A answer (not an official statement) says WinPE cannot be redistributed inside a third-party product | Never ship WinPE. The admin supplies their own Microsoft media. Read the EULA before distributing |
| **Secure Boot.** iPXE has a Microsoft-signed shim and wimboot is signed, but reports say some shim builds chain only to the 2011 certificate, so PCs trusting only the 2023 one would not boot | Secure Boot passed in Phase 0 on a VM trusting both. Ship the 2011+2023-signed shim (ipxe/shim 16.1) and offer the 2023-signed Windows boot manager; still test on a 2023-only PC. Fallbacks: Microsoft's own signed boot manager over TFTP, or USB media |
| **Reboots and hardware variety** | Saved state before each step, resume tests at each reboot, driver packages by model, testing on real PCs before v1 |
| **Accidental mass wipe** | Safeguards in section 4, built in Phase 5 and not deferred |
| **Unsigned Windows binaries.** They run, but downloads can trigger SmartScreen, UAC shows "Unknown publisher", and Smart App Control or strict company policy can block them | Fine for the lab. Publish SHA-256 checksums and build from public CI. Look at signing (paid, or a free open-source programme) once there are outside users |
| **Scope growth** | New features go to Phase 8 unless they block a phase's "done when" |

Sources: [Microsoft Q&A on WinPE distribution](https://learn.microsoft.com/en-us/answers/questions/5933103/commercial-distribution-of-windows-pe-with-proprie),
[iPXE Secure Boot](https://ipxe.org/secboot),
[iPXE shim reviews](https://github.com/ipxe/shim-review),
[kvm-it PR on iPXE shim CAs](https://github.com/spilloid/kvm-it/pull/15).

## 8. Decisions

Settled 2026-12-24:

1. **Console:** browser UI plus a Windows desktop app in v1, both showing the same interface.
2. **Use:** the owner's own lab, published publicly for anyone to use.
3. **Managed and deployed OS:** Windows only.

### What publishing publicly adds
- Original name, icons and artwork; describe it as "SCCM-style", with no Microsoft branding.
- Never commit or release WinPE, Windows images, ADK files, product keys or lab secrets.
- Third-party components (iPXE, wimboot, wimlib) keep their own licences; include notices and check terms before bundling.
- Secure defaults: no default passwords, unknown-computer imaging off, a security contact in the README.

Licence: Apache-2.0, chosen on 2026-12-29. Still open: whether **OpenSite** stays the final name.

### Added after Phase 7 (0.8.0)

Built: only approved desktop consoles may sign in (each has its own key), allowed addresses for the console, security roles for Active Directory groups with nested membership, and a new look for the web console and the Windows app.
Tested with a Samba domain, and with a Microsoft domain controller on 2026-12-27.

**First real Windows installed** (Windows 11 Enterprise evaluation, x64, emulated, Secure Boot on). It found these faults, now fixed:
- Windows asked for region and keyboard when the answers left them out.
- A power cut right after the installation could leave the agent's settings empty. They are now written through to the disk.
- Windows creates "defaultuser0" and shows first-run pages even if the answers hide them all. Creating an account, `SkipUserOOBE` and an automatic sign-in in the
  answers did not stop that, so the agent ends it, restarts once and deletes the account.
- The agent service missed the 45 seconds that Windows gives a service to start, and the installation stopped. It gets 3 minutes until the installation is finished.

How far this is proven: a complete installation from PXE took 2 hours 25 minutes before the last two fixes. With them, only the part from the first start of the new
Windows was run again, from a saved disk. A complete run with the final version, real hardware, joining a domain and signing in to the new Windows are still open.
If the agent did not start at all during the first start, nothing recovered the installation; see 0.9.0.

### 0.11.0

Uploads from the administrator's PC were rebuilt: in parts, with resume, unpacking of `.zip` files, and a page that starts with the file. Guides, policies and GitHub workflows for others to use the project.
Fixed: with PostgreSQL 18, deleting something that is in use gave a server error instead of the reason, because that version reports it with another code.

Tested on Windows 11 Arm64 with PostgreSQL 18: 161 unit and integration tests, and the browser test with a real site, for the first time since 0.9.1. A real Windows 11 ISO (7.66 GB)
was sent through the browser while the server was restarted; it arrived identical and became an operating system image and a boot image.
Seen twice and not explained: the test `An_application_for_the_signed_in_user_waits_for_one` found no report from its pretend computer. It did not happen in the runs after that.
**Not tested:** this version with real agents or distribution points, an upload over a slow network, and an installation of a computer.

### 0.10.0

The console got a new layout: workspaces in the top bar, actions in one row (the rest under **More**), details beside the list on wide screens and below it on others,
columns that follow the window or can be chosen and resized, a light or dark theme by choice, and dialogs that never get higher than the window. The desktop app fits the screen,
remembers its size and zoom, and leaves its menu to the page. `tests/e2e/layout.mjs` checks seven window sizes and needs no site.
**Not run on this version:** the complete browser test with a real site and database (`tests/e2e/run-local.sh`), because its lab was removed. Its helpers were adapted.

### 0.9.1

Fixed: when choosing a domain group or user, the list showed its first item as chosen although it was not, and a click on it did nothing. In the user list a search
could also hide the chosen user while another one looked chosen. Tested by `tests/e2e/lists.mjs`, which needs no site.

### 0.9.0

Built: Windows updates (rings, approvals, deadlines); software for the signed-in user; older versions of images; selecting several items at once; steps for network settings,
BitLocker and Windows updates; a progress window in the new Windows; a second way to start the agent, which also ends first-run pages that are stuck.

Proven: the rules, by automatic tests with a pretend computer; searching for updates with the real Windows Update; an installation from PXE with the stand-in system; the console in a browser.
**Proven with Windows 11 in the emulated lab on 2026-12-28:** the progress window over the lock screen, a fixed address, BitLocker with the recovery password at the site
(fully encrypted, bound to Secure Boot), and an agent that was disabled for the first start: the second start brought it back, and the installation finished.
The first full run failed at BitLocker, because Windows called the TPM ready before it owned it. The step now lets Windows finish that. The run that passed went on from a copy
of the disk made before the first start of Windows.
**Not proven:** installing an update, running a program as the signed-in user, ending first-run pages after 30 minutes, joining a domain, and real hardware.
To repeat the lab run: `TPM=1 MODE=windows ISO=<file> tests/lab/osd.sh win sb 36000 <server> <dp>`.
