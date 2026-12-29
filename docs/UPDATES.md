# Windows updates

Each agent asks Windows Update what its computer needs, every 12 hours, and reports it. The site decides what is installed, and when.
Files come from where Windows gets them: Microsoft, or the WSUS server that the computer is set to. OpenSite does not store updates.

## Update rings

**Software Library > Windows Updates > Update Rings > Create Update Ring.** A ring belongs to a collection. Without a ring, updates are only listed.

A usual start is two rings: a few test computers first, then everyone else some days later.

| Setting | Meaning |
|---|---|
| Kinds | Security, critical, definitions, and so on. Drivers and new versions of Windows are off unless you choose them |
| Only approved updates | Nothing installs until someone approves it |
| Days after the release | How long to wait, so that a bad update is noticed first |
| Deadline | People can install from Software Center until then; afterwards it happens by itself |
| Order | A computer in several rings follows the first one |

- Updates are downloaded when they become available. Once one is due, all that are available are installed with it, so that one restart is enough.
- Maintenance windows count, unless the ring ignores them. The window must stay open for the **time needed**. An installation that takes longer is not stopped.
- If an update needs a restart, people see the countdown from **Client Settings**.
- What fails is tried again after 1, 4 and 16 hours, then daily. **Devices > Search for Updates** looks and tries again at once.

**The ring switches off the automatic updates of Windows**, because Windows would otherwise install everything by itself. If a group policy already sets this, it stays as it is.
Automatic updates come back when the computer leaves its ring, when the agent is removed, or when the site has not been reached for 14 days.

## Decisions

Under **All Updates**, select one or more updates:

- **Approve:** every active ring installs it without waiting for its age. The deadline of the ring still counts.
- **Install Urgently:** the same, with the deadline now.
- **Decline:** no ring installs it. It is not removed where it is installed.
- **Leave to the Rings:** takes the decision back.

Previews and other optional updates are only installed when approved. Updates of a kind that OpenSite does not know count as **Other** and also need approval.

## During an installation

The task sequence step **Install Windows Updates** installs what is offered at that moment. Some updates only appear after others, so add it twice to get them all.

## Permissions

The role **Software Update Manager** can approve updates and change rings. Administrators who are limited to some collections can only look.
