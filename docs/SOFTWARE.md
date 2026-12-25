# Applications and deployments

| | Use it for |
|---|---|
| **Application** | Software that should stay installed. The agent checks with detection rules whether it is there, before and after installing |
| **Package with a program** | A command that runs once on each computer, such as a script |

Everything runs as SYSTEM without a window, so use the installer's silent options.

## Create an application

**Software Library > Applications > Create Application.** Add one or more **deployment types**; each computer uses the first one whose requirements it meets.

- **Content:** a folder from your browser or on the site server. For an .msi file, **Use its details** fills in name, version, commands and detection.
- **Commands:** run in the content folder. `.cmd`, `.ps1` and `.msi` files work too. Put paths with spaces in quotation marks.
- **Detection:** file, registry, Windows Installer product, or a PowerShell script that writes any text if the application is installed. All rules must match.
- **Requirements:** processor, Windows client or server, build, memory, free disk space.
- **Relations:** dependencies are installed first. Superseded applications can be uninstalled first.

Distribute the content before you deploy.

## Deploy

Select an application, or a package that has programs, and choose **Deploy**.

| Purpose | What happens |
|---|---|
| Available | People find it in **Software Center** in the Start menu |
| Required | It installs by itself at the deadline. If somebody removes it, the agent puts it back within about 6 hours |

- Connected agents get a new deployment within seconds, others at their next check-in. The agent remembers its deployments, but it needs the site server
  to download files. While the server is away, only software without files, or already downloaded, is installed.
- A failed installation is tried again after 1, 4 and 16 hours, then daily. **Run Again** tries at once and also repeats programs that succeeded.
- The computer restarts only if the deployment allows it, after a countdown set in **Client Settings** (60 minutes by default).
- If install and uninstall of the same application are both required, install wins.

**Maintenance windows** belong to device collections. A computer with at least one window runs required software, and restarts, only inside a window
that is as long as the longest run time (60 minutes unless you change it). A deployment can ignore windows. Software Center can always be used.

## Follow the results

**Monitoring > Deployments** shows counts, and each computer's status, exit code and message. A device's **Deployments** tab shows the same from its side.
On the computer, see `C:\Program Files\OpenSite Agent\agent.log`.

## Permissions

Creating applications and deploying them are separate permissions. Changing the content or commands of something already deployed needs the deploy permission too,
because it runs on computers.

## Not possible yet

Running as the signed-in user, repeating schedules, downloading before the deadline, deadlines in each computer's own time zone, deployments to users.
Upgrading an agent adds Software Center; its notification icon appears after the next sign-in.
