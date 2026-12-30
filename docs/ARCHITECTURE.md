# How OpenSite works

```
  Console (browser or Windows app)
            | HTTPS 8643
  +---------v----------------------------+
  | Site server                          |        PostgreSQL
  |  console API, roles, audit log       |<-----> settings, inventory,
  |  policies, collections, deployments  |        status
  |  content library, certificates       |
  +-----+--------------------------+-----+
        | content, HTTPS 8643      | policy and status, HTTPS 8643
  +-----v--------------+     +-----v------------------+
  | Distribution point |---->| Managed computer       |
  | Windows or Linux   |8644 |  agent service, or     |
  | content, PXE boot  |     |  the same agent in     |
  +--------------------+     |  Windows PE            |
                             +------------------------+
```

A small site needs only the site server: it is a distribution point too.

## The parts

| Folder | What it is |
|---|---|
| `src/OpenSite.Server` | Site server: ASP.NET Core, one file, Windows service or systemd unit. The SQL scripts in `Sql/` run in order at start |
| `src/console` | Web console: React and TypeScript, built into the server |
| `src/OpenSite.Desktop` | Windows app that shows the console in WebView2 and holds a key for approved consoles |
| `src/OpenSite.Agent` | Windows agent. The same program runs task sequences in Windows PE |
| `src/OpenSite.SoftwareCenter` | Software Center and the progress window. Part of the agent |
| `src/OpenSite.DistributionPoint` | Distribution point for Windows and Linux |
| `src/OpenSite.Boot` | Network boot (DHCP answers, TFTP, HTTP) and boot media |
| `src/OpenSite.Protocol` | What they share: messages, content format, certificates, reading of `.wim` and `.inf` files |

## Content

Files are cut into parts of about 4 MB, chosen by their content and named by their SHA-256. Equal parts are stored and sent once, so a new version only costs what changed.
A manifest lists the files and parts of one version. Everyone who receives a part checks its hash.

An upload from the console goes to `<content folder>/source` first, in requests of 16 MB. The library then reads it from there.
The uploaded file stays, because **Update Content** reads it again.

## Trust

- Each site has its own certificate authority. Agents and distribution points get a certificate when they join, with a one-time or limited command, and use it for every request.
- Policies and task sequences are signed by the site. Agents refuse anything else.
- Downloads need a short-lived ticket for one computer and one piece of content.
- Every console request needs a permission. A function that declares none is refused, not open.
- Secrets such as passwords in task sequences are encrypted in the database. The key is in the data folder, not in the database.

What this does and does not protect against is in [SECURITY.md](../SECURITY.md).

## How an installation runs

1. The computer asks for a network start. The distribution point answers beside the existing DHCP server, if the site has something for this computer.
2. Signed iPXE loads Windows PE over HTTP, together with the agent and the site's certificate.
3. The agent proves which computer it is, gets the signed task sequence and writes every step to disk before it starts.
4. After the restart, the agent in the new Windows goes on with the next step.

The reasons behind these choices, and what was tested in each version, are in the [development log](../PLAN.md).
