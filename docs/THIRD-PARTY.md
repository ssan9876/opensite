# Third-party software

Programs that the server hands out unchanged, so that computers can start from the network. `packaging/build.sh` downloads them from their
makers and checks their SHA-256. They are separate programs; OpenSite is not linked with them.

| File | From | Licence | Source code |
|---|---|---|---|
| `ipxe.efi` | iPXE 2.0.0 | GPL-2.0-or-later, with the Unmodified Binary Distribution Licence | https://github.com/ipxe/ipxe/tree/v2.0.0 |
| `ipxe-shim.efi` | iPXE's build of shim 16.1 | BSD-2-Clause | https://github.com/ipxe/shim/tree/ipxe-16.1 |
| `wimboot` | wimboot 2.9.0 | GPL-2.0-or-later | https://github.com/ipxe/wimboot/tree/v2.9.0 |

Libraries inside the server: .NET and ASP.NET Core (MIT), Npgsql (PostgreSQL licence), Dapper (Apache-2.0), LTRData.DiscUtils (MIT, reads ISO files),
Novell.Directory.Ldap.NETStandard (MIT), SSH.NET (MIT), BouncyCastle (MIT), React (MIT). The console program also contains the Microsoft Edge WebView2 SDK
(BSD-3-Clause, Copyright (C) Microsoft Corporation). The build files list the rest.

**Not included:** Windows, Windows PE and anything else from Microsoft's installation media. You supply those under your own licences.
