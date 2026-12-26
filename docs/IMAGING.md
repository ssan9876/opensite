# Installing Windows from the network

A computer starts from the network, gets Windows PE, and a **task sequence** erases its disk, installs Windows, the agent and applications.

> **Status:** tested from PXE to managed device in an emulated lab, with Secure Boot on, using a small stand-in instead of a real Windows image.
> A real Windows image, joining a domain and real hardware are **not tested yet**. Try it on a computer that you can afford to erase.

## What you need

- 64-bit (x64) computers with UEFI. Legacy BIOS and Arm64 computers cannot start from the network.
- A Windows PE for x64: `winpe.wim` from the Windows ADK's Windows PE add-on, or `sources\boot.wim` in a Windows ISO.
- A Windows installation: an ISO file, or its `install.wim` or `install.esd`. OpenSite contains no Windows; you need your own licences.
- A DHCP server on the network, such as your router. It stays as it is: OpenSite only adds the boot information.

## Set it up

1. **Administration > Distribution Points >** your server **> Properties**: switch on **Start computers from the network (PXE)**. The Summary tab says
   whether it is ready. The server must be in the same subnet as the computers, or the router must forward DHCP requests to it.
2. **Software Library > Boot Images > Add Boot Image**, and **Operating System Images > Add Operating System Image**. Distribute both to that server.
   The files are never changed; OpenSite adds its own part when a computer starts.
3. **Task Sequences > Create Task Sequence.** Choose the image and edition, computer name, administrator password, domain and applications.
4. Make the computer known: it is, if it has the agent. For a new one use **Devices > Import Computer** with its network address (MAC).
   Put it in a collection.
5. **Deploy** the task sequence to the collection, then start the computer from the network (often F12).
6. Follow it under **Monitoring > Operating System Deployments**, with a live log.

| Purpose | What happens at the computer |
|---|---|
| Available | "Press any key within 10 seconds", then a menu. Otherwise it starts from its disk |
| Required | It starts **without asking and erases the disk**, once per computer |

To install a computer again, choose **Devices > Allow Deployment Again**. This also stops a run that hangs.

## Safeguards

- A required deployment names the computers and must be confirmed with their number. It is refused above a limit (25, in **Deployment Settings**).
- **Device Collections > Protect**: members are never offered an operating system, whatever other collections they are in. Do this for your servers.
- Computers that the site does not know get nothing, unless you switch on **Offer to unknown computers** and deploy to *All Unknown Computers*.
  That is only possible as *available*. Set a password as well.
- Before anything is erased, the site checks that the computer can get the image and all software from a distribution point of its boundary group.
- The disk is erased only by a Windows PE that runs from memory, on an internal disk of at least 30 GB. USB disks and memory cards are left alone.
- A step that was interrupted by a power cut is never repeated by itself; it counts as failed.

## Security

Starting from the network has no protection by its nature: another machine on the same network can pretend to be the server or a known computer. What OpenSite does about it:

- The signed loader works with Secure Boot. OpenSite's own program and settings travel over plain HTTP, so use a separate network for installations if you do not trust yours.
- From Windows PE on, connections to the site are encrypted, its certificate is checked, and the task sequence is signed.
- Passwords and product keys are stored encrypted, never shown again, and fetched one at a time by the run that needs them. **A computer being installed can read
  the passwords of its sequence**, so use an account for joining the domain that can do nothing else.
- The local administrator password is set after Windows Setup, not written into its answer file.

## If something goes wrong

- **Nothing happens at the computer:** check the PXE line on the distribution point, that the computer is in the collection, that boot image *and* deployment are
  there, and that it is not protected. Another DHCP or PXE service on the same server blocks the ports.
- **"No driver for the network adapter":** add the driver to the boot image with DISM. Driver management in the console comes in Phase 6.
- **The task sequence fails:** the message stays on the screen for 5 minutes. The log is in the console; on an installed computer also in `C:\Program Files\OpenSite Agent\osd.log`.
- **Allow a command prompt after a failure** in Deployment Settings helps while testing.

Not built yet (Phase 6): the full task sequence editor, driver packages, capturing images, USB media, variables per collection, and starting from a running Windows.
