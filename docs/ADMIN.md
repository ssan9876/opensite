# Running a site

For whoever looks after the site server. Setting it up is in [INSTALL.md](INSTALL.md).

## Before you rely on it

- [ ] You have read [what is proven and what is not](../README.md#status), and tried your own computer models on devices that may be erased.
- [ ] The daily **backup** runs to another machine, its password is kept elsewhere, and you have restored it once on a test server.
- [ ] The content folder is copied too, or you still have all source files.
- [ ] **Servers and other important computers** are in a collection with **Protect** on, so that they are never offered an operating system.
- [ ] Each administrator has an own account with only the roles needed. At least two are Full Administrators, one of them local.
- [ ] **Console Access** allows only the addresses or consoles you use.
- [ ] Only the [ports you need](INSTALL.md#ports) are open, and none from the internet.
- [ ] The account for joining the domain can do nothing else.
- [ ] A monitoring tool watches the site (below), and someone looks at **System Status**.
- [ ] New agents and Windows updates reach a small test collection first.

## Watch it

`https://<server>:8643/healthz` answers `ok` with status 200 if the site and its database work, and status 503 if not. It needs no sign-in and says nothing else.
Most tools must be told to accept the site's own certificate. Also watch the free space of the content folder.

## Free some space

Uploaded files stay in `<content folder>/source` after they were read, because **Update Content** reads them again. In any wizard that takes files, choose
**Or use files that are already on the site server**. **Delete** removes what no image, package or application uses. The content library itself is cleaned once a day.

## Back up

**Administration > Site Backup > Properties.** Choose a folder, an hour and a password. The site then writes one encrypted file a day and keeps the newest ones.
**Back Up Now** makes one at once. Each file is read back before it counts, and a failure appears under **Monitoring > System Status**.

- Use another disk or a mounted network share. On Linux the service account `opensite` must be able to write there, and it cannot see `/home`.
- Keep the password somewhere else. **Nobody can restore a backup without it.** Changing it does not change earlier files.
- A backup has everything except the content folder (`/var/lib/opensite/content` unless you chose another). Copy that folder with your usual tool.

The command works too, for example before an upgrade: `opensite-server backup /mnt/backup/before.osbackup`. It asks for the password,
or takes it from the environment variable `OPENSITE_BACKUP_PASSWORD`. `check-backup` reads a file without restoring it.

## Restore

On a new or reinstalled server with the **same host name**, because agents and distribution points look for that name:

1. Install PostgreSQL and the same version of the site server, or a later one. Do not go through the setup wizard. If the server is a site already, stop: restore refuses to run there.
2. Stop the service: `systemctl stop opensite-server`, or on Windows `Stop-Service OpenSiteServer`.
3. Run `opensite-server restore <file>`. The database must be new or empty; it is created if the login may do that. For another database than before, add
   `--database "host;port;name;user"`. For another content folder, add `--content <folder>`.
4. Copy the content folder back, readable and writable for the service. Without a copy, use **Update Content** on each item, which needs its source folder.
5. Start the service.

Windows and Linux can be swapped: give `--content` a path that is valid on the new server.
Computers that joined after the backup was made must run an install command again. Everybody signs in again.

## Upgrade

1. Make a backup.
2. Install the new package, or run the new `OpenSiteServerSetup.exe`. The database is upgraded at the next start. Going back to an older version means restoring the backup.
3. **Distribution points** follow by themselves once nobody has downloaded from them for ten minutes, or after a day. Turn this off in a distribution point's properties.
4. **Agents** follow when you choose a collection under **Client Settings > Upgrade agents in**. Start with a small test collection, then choose All Systems. Large collections spread over two hours.

A new version that does not keep running is replaced by the earlier one. The reason appears in the details of the device or distribution point, and it is tried again after a day.
Software Center's notification icon returns when the person next signs in.

**From version 0.6 or earlier:** those agents and distribution points cannot upgrade themselves yet. Run their install command, or **Install Again**, once.
That also moves a Windows distribution point from the SYSTEM account to one that can only write to its own data and content.

## Let others help, but only with some computers

**Security > Administrative Users > Add User**, page **Limits**, or the user's properties. Someone limited to a collection sees and manages only its devices, can make collections
inside it, and can deploy existing software and task sequences to them. Whatever the roles say, they cannot change software, images, servers, settings or other users,
nor the collection that is the limit. At least one Full Administrator must stay without a limit.

## Choose who can open the console

**Security > Consoles > Console Access** has two settings. Neither affects agents, distribution points or network boot.

**Only allow approved consoles** stops sign-in from web browsers. Every OpenSite Console app has its own key, which Windows does not give out again.

1. Sign in once with the app. It appears under **Consoles** as *Waiting*.
2. Compare its code with the one in the app under **Help > About**, then choose **Approve**.
3. Turn the setting on **from an approved app**. Browsers and consoles without approval are signed out.

From then on, a new app is refused at its first sign-in but added to the list, so another administrator can approve it.
The key belongs to one Windows user and one server address: another user, or connecting by IP address instead of name, needs an approval of its own.
The web pages themselves can still be opened in a browser, but they only say to use the app.

**Allowed addresses** limits the console to certain computers or networks. The site server itself is always allowed.

The site refuses changes that would lock out the console you are using. If you are locked out anyway, for example because the only approved PC is gone,
run `opensite-server reset-console-access` on the site server. It allows browsers and all addresses again; approvals stay.

## Size

Measured with 1,000 simulated agents on one machine with 12 processor cores that also ran PostgreSQL and the agents: all enrolled in 9 seconds and sent their inventory in 5.
With all of them connected, **Check Policy** reached every one and was answered within 4 seconds. The server used about 500 MB of memory. Downloads were not part of this test.

The site uses up to 40 database connections. PostgreSQL allows 100 by default, which is enough unless other programs share it.
To repeat the test on a **test site**: `dotnet run --project tests/load -c Release -- <host> 8643 <admin> <password> 1000`. It creates devices named LOAD-00001 and so on, and deletes them again.

## When something is wrong

| Look at | For |
|---|---|
| **Monitoring > System Status** | Problems the site noticed, newest first |
| **Monitoring > Audit Log** | Who changed what |
| `https://<server>:8643/healthz` | Whether the server runs and reaches its database |
| `journalctl -u opensite-server`, or the Windows Application log | The server does not start |
| `C:\Program Files\OpenSite Agent\agent.log` | One computer: policy, downloads, installations, upgrades |
| `journalctl -u opensite-dp -u opensite-dp-upgrade` | One Linux distribution point |

**An upload does not finish:** choose the same file again; it goes on where it stopped. If it stops at once, the message says why, usually too little free space.

`opensite-server reset-password <user>` lets a locked-out administrator in again. `opensite-server reset-console-access` allows web browsers and all addresses again. `opensite-server fingerprint` shows the certificate to compare.
