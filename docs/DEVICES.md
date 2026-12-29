# Agents, collections and Active Directory

## Install the agent

In the console choose **Assets and Compliance > Devices > Install Agent**. Run the command it gives you in PowerShell, as administrator,
on Windows 10, 11 or Server. For many computers, put it in a Group Policy startup script,
or use **Install Remotely** (see [Content and distribution points](CONTENT.md#install-agents-remotely)). The computer must reach the site server on TCP 8643.

- The command holds a secret and is shown once. Keep it private; delete it under **Agent Install Commands** when you are done.
- Running it again upgrades the agent and keeps the device. Agents can also upgrade themselves, see [Running a site](ADMIN.md#upgrade).
- A reinstalled computer is refused while its old device exists. Delete the device, or create a command that allows replacing devices.
- Remove an agent with `& "C:\Program Files\OpenSite Agent\opensite-agent.exe" uninstall`. The log is `agent.log` in the same folder.

Agents need no open port. They keep one request open to the server, so **Collect Inventory** and **Check Policy** arrive within seconds.
Each agent has its own key, which cannot be exported, and accepts only policies signed by its own site.

## Collections

A collection has rules: **Direct** (one device), **Query** (inventory conditions), **Include** and **Exclude** (other collections).
Members must also be in the limiting collection. Exclude always wins.

Tests joined with "And, on the same item" must be true for one item, for example one program with a certain name *and* version.
User collections work the same way with Active Directory users and their groups. Software can be deployed to them.

If a required task sequence that erases computers is deployed to a collection, adding computers to it needs the permission to deploy operating systems,
and so does taking computers out of a protected collection. Computers can still enter by themselves through a query, so prefer direct rules for such collections.

"Does not have" skips devices that have not sent inventory yet. If a rule fails, the collection keeps its members and shows an error.

## Several devices at once

Hold Ctrl or Shift to select more devices, or press Ctrl+A. Then add them to a collection, collect inventory, block or delete them together.

## Active Directory

**Administration > Active Directory Domains > Connect Domain** needs a domain controller and an ordinary account that can read the directory.
Discovery adds computers, including those without an agent, and users. To let someone sign in to the console, turn on console sign-in
for the domain, then add them under **Administrative Users**. They sign in as `DOMAIN\user` or `user@domain`.

To give access to a whole group, use **Security > Administrative Groups > Add Group**. Its members, and members of security groups inside it, can then sign in.

- Someone who leaves the group is signed out within about 15 minutes, if the domain controller can be reached. Changes to the group's roles count at once.
- In several groups with the same limit, the roles add up. If the limits differ, only what *all* of those groups allow is given.
- Someone who is also listed under **Administrative Users** has only the access given there. To keep one member out, add them there and disable them.
- A user's primary group (normally Domain Users) does not count, because Active Directory does not list its members.

Connections are always encrypted, so the domain controller needs a certificate. Without a certificate authority you can make one
on the domain controller, in PowerShell as administrator. LDAPS picks it up by itself, sometimes only after a restart:

    New-SelfSignedCertificate -DnsName dc1.lab.example -CertStoreLocation Cert:\LocalMachine\My

The console then shows its fingerprint and asks whether to trust it.

Keep at least one local Full Administrator, for when the domain cannot be reached. The site insists on this.
