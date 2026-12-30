# OpenSite

Manage Windows PCs from your own server: install Windows over the network, deploy software and updates, and keep an inventory.
The console and the concepts will feel familiar if you know Microsoft Configuration Manager (SCCM). The code is original, and the project is not affiliated with Microsoft.

![Devices in the OpenSite console](docs/images/devices.png)

> **Before you use it:** OpenSite is young. Windows 11 has been installed with it only in an emulated lab, and **not yet on real hardware**.
> There has been no professional security audit. Try it in a test network, on computers that may be erased. [What is proven and what is not](#status)

## What it does

- **Install Windows** from the network (PXE), a USB stick or the running system, with a task sequence editor, drivers by model, domain join and BitLocker
- **Upload from your PC:** drag Windows ISO files, images and driver packages into the browser; interrupted uploads continue
- **Deploy software** as available or required, with detection rules, dependencies, maintenance windows and a Software Center
- **Windows updates** with rings, approvals and deadlines
- **Inventory and collections** by rules, with Active Directory discovery and sign-in
- **Distribution points** on Windows or Linux, close to your computers
- **Administration:** roles, limits to certain computers, audit log, encrypted backups, agents that upgrade themselves

The site server runs on Linux or Windows, x64 or Arm64, with PostgreSQL. Managed computers run Windows 10, 11 or Server.

| Add an image | Edit a task sequence |
|---|---|
| ![Uploading a Windows image](docs/images/upload.png) | ![The task sequence editor](docs/images/editor.png) |

## Start

On Ubuntu, with a package from **Releases**:

    sudo apt install postgresql
    sudo -u postgres createuser --createdb --pwprompt opensite
    sudo apt install ./opensite-server_<version>_amd64.deb
    sudo cat /var/lib/opensite/setup-token.txt

Then open `https://<server>:8643/` and enter the setup code. **[Getting started](docs/GETTING-STARTED.md)** continues from there to the first installed computer.

## Guides

| | |
|---|---|
| [Getting started](docs/GETTING-STARTED.md) | The first computer, step by step |
| [Install a site server](docs/INSTALL.md) | Requirements, ports, Windows and Linux, unattended setup |
| [Running a site](docs/ADMIN.md) | Checklist for real use, backup, upgrade, permissions, monitoring, problems |
| [Installing and capturing Windows](docs/IMAGING.md) | Images, drivers, network boot, task sequences |
| [Agents, collections and Active Directory](docs/DEVICES.md) | |
| [Applications and deployments](docs/SOFTWARE.md) | |
| [Windows updates](docs/UPDATES.md) | |
| [Content and distribution points](docs/CONTENT.md) | |
| [How it works](docs/ARCHITECTURE.md) | The parts, and how they trust each other |
| [Build, test and release](docs/DEVELOPMENT.md) | |

## Status

| Area | How far it is proven |
|---|---|
| Site server on Ubuntu | Tested, including upgrade and restore |
| Site server on Windows, `.rpm` packages | Built, hardly tested |
| Installing Windows 11 from the network | Works in an emulated lab with Secure Boot. Real hardware: not tested |
| Capturing a computer | Tested only with a stand-in for Windows |
| Joining a domain during an installation | Not tested |
| Agent, inventory, software deployment | Tested on Windows 11. As the signed-in user: not tested |
| Windows updates | Searching works with the real service. Installing one: not tested |
| Size | 1,000 simulated agents on one server |

If you try one of these, a [hardware report](../../issues/new/choose) helps a lot, also when everything worked.

## Help and security

Questions and bugs: [issues](../../issues). Security problems: privately, see [SECURITY.md](SECURITY.md). Would you like to help? [CONTRIBUTING.md](CONTRIBUTING.md)

## Code signing policy

The Windows programs are not signed yet; we are applying to the [SignPath Foundation](https://signpath.org). The [code signing policy](docs/CODE-SIGNING.md) names
the people responsible and what will be signed. OpenSite sends nothing to its makers: [privacy](docs/PRIVACY.md). To remove it: [uninstall](docs/INSTALL.md#remove).

## Licence

[Apache-2.0](LICENSE).

Third-party programs keep their own licences: [list](docs/THIRD-PARTY.md). OpenSite contains no Windows or Windows PE. You need your own media and licences.
Windows, SCCM and Configuration Manager are trademarks of Microsoft.
