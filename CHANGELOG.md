# Changes

The newest version comes first. Read [Upgrade](docs/ADMIN.md#upgrade) before you install one. Details of what was tested are in the [development log](PLAN.md).

## 0.11.0

**Uploading from your PC**
- The wizards for operating system images, boot images and driver packages start with the file: drag it in or choose it. The name is filled in from it.
- An upload that is interrupted goes on where it stopped, also after closing the console.
- A `.zip` file with drivers is unpacked on the server.
- One Windows ISO can become the operating system image and the boot image together.
- Wrong files are refused before they are sent. An upload never replaces files that something else uses.
- The site server is selected for new images and driver packages, so that they can be used at once.
- Uploaded files that nothing uses can be deleted in the console. Unfinished uploads are removed after a week.

**Running a site**
- Fixed: with PostgreSQL 18, deleting something that is in use gave a server error instead of the reason.
- `/healthz` tells monitoring tools whether the site works.
- New guides: getting started, architecture, development, security.
- Packages can be built by GitHub, with checksums.
- The Windows setup says what it changes and asks before it installs. For scripts there is `install --quiet`.
- All programs show the same product name and version in their file details. New pages: privacy, code signing policy.

## 0.10.0

- New console layout that fits the window, with a light and a dark theme.

## 0.9.1

- Fixed: choosing a domain group or user.

## 0.9.0

- Windows updates with rings and approvals, BitLocker with recovery keys, software for the signed-in user, versions of images, several items at once.

## 0.8.0

- Approved consoles, allowed addresses, roles for Active Directory groups. First installation of a real Windows 11, in an emulated lab.

## 0.7.0

- Backup and restore, agents and distribution points that upgrade themselves, administrators limited to collections, user collections, repeating deployments.
