# Applications and deployments

| | Use it for |
|---|---|
| **Application** | Software that should stay installed. The agent checks with detection rules whether it is there, before and after installing |
| **Package with a program** | A command that runs once on each computer, such as a script |

Everything runs as SYSTEM without a window, so use the installer's silent options.

## Create an application

**Software Library > Applications > Create Application.** Add one or more **deployment types**; each computer uses the first one whose requirements it meets.

- **Content:** a folder from your browser or on the site server. For an .msi file, **Use its details** fills in name, version, commands and detection.
- **Install as:** the computer (SYSTEM, for everyone) or the signed-in user, for programs that belong to one person. As the user it has no administrator rights, can only read the content
  folder, waits until somebody is signed in, and is installed again for the next person. Detection then also sees that person's files, `HKCU\` and variables such as `%LOCALAPPDATA%`.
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
- **Repeat** runs a required deployment again every so many days, weeks or months, counted from the deadline on each computer's own clock. A computer that was off runs it once when it is back.
- **Download the files before the deadline** fetches content at a random moment after the deployment becomes available, so that not all computers download at once.
- A failed installation is tried again after 1, 4 and 16 hours, then daily. **Run Again** tries at once and also repeats programs that succeeded.
- The computer restarts only if the deployment allows it, after a countdown set in **Client Settings** (60 minutes by default).
- If install and uninstall of the same application are both required, install wins.

**To people instead of computers:** deploy to a user collection (**Assets and Compliance > User Collections**, filled from Active Directory). The software goes to the computer where such a
person is signed in, and runs as SYSTEM unless the application installs as the signed-in user. This decides who is offered something; it is not a secret. The site believes the user name that a computer reports, so somebody who controls a
managed computer can see what is deployed to any user. Do not put licence keys or passwords in commands or content.

**Maintenance windows** belong to device collections. A computer with at least one window runs required software, and restarts, only inside a window
that is as long as the longest run time (60 minutes unless you change it). A deployment can ignore windows. Software Center can always be used.

## Follow the results

**Monitoring > Deployments** shows counts, and each computer's status, exit code and message. A device's **Deployments** tab shows the same from its side.
On the computer, see `C:\Program Files\OpenSite Agent\agent.log`.

## Permissions

Creating applications and deploying them are separate permissions. Changing the content or commands of something already deployed needs the deploy permission too,
because it runs on computers. If a deployed task sequence uses it, that is the permission to deploy operating systems.

## Not possible yet

Deadlines in each computer's own time zone.
Upgrading an agent adds Software Center; its notification icon appears after the next sign-in.
