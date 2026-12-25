# Phase 0 spike (throwaway)

UEFI PXE from Linux -> signed iPXE -> wimboot -> WinPE x64 -> our C# engine ->
partition, apply WIM, make bootable -> reboot -> engine resumes from saved state.

Not production code. Microsoft files (WinPE, BCD, boot manager) are never stored here.
**The engine wipes disk 0**; it only proceeds if the lab server hands it a token. Do not run it on a real PC.

## Results, 2026-12-24 (emulated x64 PC on an Arm host)

| Check | Result |
|---|---|
| PXE from Linux beside an unmodified DHCP server (proxyDHCP) | Pass |
| Boot image built on Linux with wimlib only | Pass |
| Self-contained .NET 10 engine in plain WinPE, no added components | Pass (not AOT; 14.8 MB) |
| Partition, apply WIM, reboot, resume: Secure Boot on | Pass, 422 s in total |
| Same with Secure Boot off | Pass, 406 s in total |
| Full Windows install, unattend, resume as a service | **Not tested**: no Windows ISO. WinPE was applied as a stand-in OS |
| Real hardware | **Not tested** |
| PC trusting only the 2023 certificates | **Not tested** |
| Our own TFTP/proxyDHCP code | **Not tested**: the spike used dnsmasq |

## Lessons for the real build

- Plain WinPE lacks common tools such as `findstr`. The engine must not depend on them, and a missing tool must not end the engine.
- In this lab wpeinit left the network card uninstalled (CM_PROB_REINSTALL, 0xC0000493), also with Microsoft's untouched
  image. `drvload` of the built-in INF plus `wpeutil InitializeNetwork` fixed it. Cause unknown, possibly emulation.
  The engine should do this for any detected network card without a working driver.
- Under QEMU 8.2 emulation, WinPE 28000 loops in wininit.exe with CPU models `max` and `Skylake-Client-v4`. Use `Nehalem`.
- Secure Boot files: the shim inside iPXE's ipxeboot.tar.gz is signed by the 2011 CA only. Use the separate ipxe/shim 16.1
  release (2011 + 2023). wimboot 2.9.0 has both. WinPE has a 2023-signed boot manager at Windows/Boot/EFI_EX/bootmgfw_EX.efi.

Run: `lab/full.sh <name> <sb|nosb> <seconds>` as root in the opensite-lab WSL distro. Set `LAB_OUT` to a work folder holding `engine-out/engine.exe`; screenshots are saved there.
