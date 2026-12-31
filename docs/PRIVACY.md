# Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

OpenSite has no telemetry, no advertising, no accounts with us and no automatic check for new versions. **The OpenSite project receives no data from your site.**
Everything goes to the site server that your organization runs, and stays in its database and folders.

## What managed computers send to their own site server

An administrator installs the agent and names the site server it reports to. It sends:

| What | Details |
|---|---|
| The computer | Name, domain, manufacturer, model, serial number, hardware ID, processor, memory, disks, network adapters and addresses, Active Directory site |
| Windows | Version, language, time zone, last start, services, state of Secure Boot and TPM |
| Software | Installed programs, missing and installed updates, results of deployments |
| The person | The name of the signed-in user, and what they ask for in Software Center |
| During an installation | Progress, errors, and the BitLocker recovery password if the task sequence turns BitLocker on |

It does not read documents, browsing history, keystrokes or the screen. An administrator can let an application or task sequence run any program, though, and is responsible for what that program does.

## What the site server also stores

- Users and groups that an administrator imports from Active Directory
- Administrators, their sessions and addresses, and an audit log of their changes
- Passwords that a task sequence, a backup or a remote installation needs; see [Security](../SECURITY.md)

People whose computers are managed should ask the organization that runs the site. That organization decides what is kept, and is responsible for telling them.

## Connections to others

| Connection | When |
|---|---|
| Your domain controllers, database, distribution points, and computers for remote installation | Only those that an administrator enters |
| Windows Update, or your WSUS server | Agents ask Windows which updates are needed, every 12 hours, and install those that a site approves. Windows makes the connection: [Microsoft's privacy statement](https://privacy.microsoft.com/privacystatement) |
| Microsoft Edge WebView2 | The console program shows its pages with this part of Windows, which can send diagnostic data to Microsoft depending on the settings of Windows. The console in a browser does not use it |

GitHub, where you download OpenSite and report problems, has [its own policy](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement).

## Delete data

- Delete a device in the console to remove it with its inventory. Removing the agent: see [Agents](DEVICES.md#install-the-agent).
- [Remove](INSTALL.md#remove) a site server, then delete its data folder and database, which are kept on purpose.
