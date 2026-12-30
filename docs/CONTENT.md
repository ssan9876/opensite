# Content and distribution points

A **package** is a folder of files on the site server. The site copies it into its content library, and **distribution points** keep copies
near your computers. To run something from a package on computers, or to install software, see [Applications and deployments](SOFTWARE.md).

## Packages

**Software Library > Packages > Create Package.** Drag files or a folder from your PC into the wizard, or pick a folder on the site server. By default only
`<content folder>/source` can be used. A Full Administrator can allow more under **Sites > Content Sources**, for example a file share path that
the site server's service account can read.

- After changing files in the source folder, choose **Update Content**. Files are stored in parts of about 4 MB, so only changed parts are sent.
- **Distribute Content** picks distribution points and groups. New versions follow by themselves.
- **Validate** reads the stored copies again and replaces damaged parts. Each server also does this by itself, every 30 days by default.
- The previous version is kept so running downloads can finish. Older ones are deleted. Images keep more; see [Versions of an image](IMAGING.md#versions-of-an-image).

## Uploads

Every wizard that takes files works the same way, in the browser and in the Windows app:

- Large files are sent in parts. After an interruption the upload goes on by itself. If you closed the window, choose the same file again.
- Each upload gets a folder of its own, so it never replaces files that something else uses. To change a package, send the new files under **Properties**.
- A single `.zip` file is unpacked for driver packages. Elsewhere it stays as it is.
- Very large files can also be copied to `<content folder>/source` with your own tools, for example `scp`. The service account must be able to read them.
- Unfinished uploads are deleted after a week. To delete finished ones, see [Free some space](ADMIN.md#free-some-space).

## Add a distribution point

**Administration > Distribution Points > Add Distribution Point.** It can be Windows or Linux with systemd, x64 or Arm64. The site server is one already.

| Method | Needs |
|---|---|
| Install from here, Linux | SSH, and root or a user with sudo. Compare the key fingerprint that is shown; the password is sent only after you accept it |
| Install from here, Windows | Windows Remote Management and an administrator account. It is on by default on Windows Server. Elsewhere run `Enable-PSRemoting` as administrator |
| Command | Nothing. Run the command as root or administrator on the server. It works once, for one day |

Passwords and keys are used for that one installation and are not stored. Network needs:

- distribution point to site server: TCP 8643
- computers to distribution point: TCP 8644, or the port you choose. The installer opens it in Windows Firewall, ufw or firewalld
- for starting computers from the network, also UDP 67, 69 and 4011 and TCP 8646 (see [IMAGING.md](IMAGING.md))
- site server to distribution point: TCP 22 or 5985 for a remote installation only

An interrupted transfer continues where it stopped. You can limit the speed and the hours, in the server's own time zone.

**Windows sign-in** uses NTLM with encrypted messages. It does not work for accounts in Protected Users or where NTLM is turned off; use the command there.
A local account other than the built-in Administrator is limited by Windows when signing in remotely, so prefer a domain account.

To remove a server, delete it in the console and run `opensite-dp uninstall` there, with `--delete-content` to delete its files too.
On Windows the program is `C:\Program Files\OpenSite Distribution Point\opensite-dp.exe`. Distribution points upgrade themselves after the site server was upgraded, unless you turn that off in their properties (see [Running a site](ADMIN.md#upgrade)).
**Install Again** does the same at once and keeps the content.

## Boundary groups

Boundary groups decide which distribution points a computer uses, by subnet, address range or Active Directory site. Computers that match none use the
**Default Boundary Group**. **Find for Computer** shows the answer for an address and a package.

## Security

The service runs with few rights: as `opensite-dp` on Linux, and as `NT SERVICE\OpenSiteDP` on Windows. A separate helper with more rights installs new versions, and only those that the site signed.

Each distribution point has its own certificate that cannot be used to act as the site server. Everything it downloads is checked against a SHA-256 hash.
A computer can only download with a short-lived ticket, signed by the site for that computer and that content.
Anyone who controls a distribution point can read the content stored there, so do not put secrets in packages.

## Install agents remotely

**Assets and Compliance > Devices > Install Remotely** installs the agent on up to 500 Windows computers over Windows Remote Management, with the same needs as above.
Results are under **Monitoring > Remote Installations**.
