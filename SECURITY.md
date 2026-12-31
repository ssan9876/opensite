# Security

OpenSite can run programs as SYSTEM and erase disks on every computer it manages. Whoever controls the site server controls them all. Protect it like a domain controller.

## Report a problem

Please **do not open a public issue**. Use **Security > Report a vulnerability** on GitHub, which is private.
Say which version you use, what an attacker needs, and how to repeat it. This is a small project without guaranteed response times.

Only the newest version gets fixes.

## What has been checked

Automatic tests cover permissions, limits, file names, signatures and certificates. An AI reviewer has read the server, distribution point and agent code once.
**There has been no professional security audit.** The review did not cover the desktop app, the parsers for WIM, MSI, driver and network boot data, or overload attacks.

## What it protects against

| Threat | Protection |
|---|---|
| Somebody on the network reads or changes traffic | TLS, with certificates issued by the site |
| A false server gives orders to agents | Agents accept only policies signed by their own site |
| Damaged or altered content | Every part is checked against its SHA-256 |
| A stolen distribution point | Its certificate cannot act as the site or sign anything |
| An administrator with too many rights | Roles, limits to collections, approved consoles, allowed addresses, audit log |
| Erasing the wrong computers | Confirmation with the exact number, an upper limit, protected collections |

## What it does not protect against

- **Network boot.** The first steps are unencrypted by their nature. Use a separate network for installations if you do not trust yours.
- **A computer during its installation** can read the passwords in its task sequence. Use an account for joining the domain that can do nothing else.
- **A distribution point** can read the content stored on it. Do not put secrets in packages.
- **Unsigned programs.** The Windows files have no publisher signature. Compare the checksums of a release. See the [code signing policy](docs/CODE-SIGNING.md).

The [checklist for real use](docs/ADMIN.md#before-you-rely-on-it) lists the settings that matter.
