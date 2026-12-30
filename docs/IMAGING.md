# Installing and capturing Windows

A computer starts Windows PE from the network, from a USB stick or from its installed Windows. A **task sequence** then erases its disk and installs Windows, drivers, the agent and applications. Another one can capture a finished computer as a new image.

> **Status:** Windows 11 Enterprise (evaluation) was installed in an emulated lab with Secure Boot on, from PXE to the sign-in screen with the agent and applications.
> Joining a domain, capturing a real Windows and real hardware are **not tested yet**. Try it on a computer that you can afford to erase.

## What you need

- 64-bit (x64) computers with UEFI. Legacy BIOS and Arm64 computers cannot start from the network.
- A Windows PE for x64: `winpe.wim` from the Windows ADK's Windows PE add-on, or `sources\boot.wim` in a Windows ISO.
- A Windows installation: an ISO file, or its `install.wim` or `install.esd`. OpenSite contains no Windows; you need your own licences.
- A DHCP server on the network, such as your router. It stays as it is: OpenSite only adds the boot information.

## Set it up

1. **Administration > Distribution Points >** your server **> Properties**: switch on **Start computers from the network (PXE)**. The Summary tab says
   whether it is ready. The server must be in the same subnet as the computers, or the router must forward DHCP requests to it.
2. **Software Library > Operating System Images > Add Operating System Image.** Drag the ISO file from your PC into the window. On the page **Image** you can
   add Windows PE from the same ISO as a boot image. Otherwise use **Boot Images > Add Boot Image**. Distribute both to that server.
   The files are never changed; OpenSite adds its own part when a computer starts. More about [uploads](CONTENT.md#uploads).
3. **Task Sequences > Create Task Sequence.** Choose the image and edition, computer name, administrator password, domain and applications. **Edit** opens the full editor.
4. Make the computer known: it is, if it has the agent. For a new one use **Devices > Import Computer** with its network address (MAC).
   Put it in a collection.
5. **Deploy** the task sequence to the collection, then start the computer from the network (often F12).
6. Follow it under **Monitoring > Operating System Deployments**, with a live log.

| Purpose | What happens at the computer |
|---|---|
| Available | "Press any key within 10 seconds", then a menu. Otherwise it starts from its disk |
| Required | It starts **without asking and erases the disk**, once per computer |

To install a computer again, choose **Devices > Allow Deployment Again**. This also stops a run that hangs.

## The task sequence editor

Steps run from top to bottom. Add them from the list, and drag them or use **Move Up** and **Move Down** to change the order. Ctrl+C, Ctrl+V, Delete and Ctrl with the arrow keys work as well.
On the **Options** tab a step or a whole group can be switched off, may fail without stopping the sequence, or gets a condition: variables, files, registry values,
installed products or a script, combined with all, any or none. The site checks the order when you save and says what is wrong.

**Variables** go into settings as `%Name%`. The sequence knows `Model`, `Manufacturer`, `SerialNumber`, `ComputerName`, `MacAddress`, `Architecture`, `OSDrive` and `InWinPE`.
Your own come from the step Set Variable, or from **Device Variables** and **Collection Variables**. A step wins over the device, and the device over its collections. Hidden values stay out of logs.

**In the new Windows** a window over the sign-in screen shows the current step until the sequence has finished.

- **Apply Network Settings** gives the computer a fixed address, or DHCP again. If it cannot reach the site afterwards, it goes back to DHCP and the step fails.
- **Enable BitLocker** needs a TPM. The recovery password is saved at the site before anything is encrypted. Read it under **Assets and Compliance > BitLocker Recovery Keys**;
  that needs its own permission, and the audit log records it. The key stays there after the device is deleted.
- **Install Windows Updates:** see [Windows updates](UPDATES.md).

## Versions of an image

To use a newer file, open **Properties** and send it. **Update Content** reads the same file again. Both make a new version if something has changed. Three versions are kept unless you change that in Properties, and only the parts that differ need space.
**Versions** lists them: go back to an earlier one, write a note, or mark one to always keep. Task sequences always use the current version.

## Drivers

1. Download the maker's driver package for administrators. A `.zip` file can stay as it is. Unpack an `.exe` or `.cab` file first, so that there are `.inf` files.
2. **Driver Packages > Create Driver Package.** Drag in the `.zip` file or the folder. Enter the models as Windows reports them, such as `Latitude 54*`. Distribute it.
3. The step **Auto Apply Drivers** gives each model its package. Without a match it takes the drivers that fit the devices in the computer.
4. If Windows PE itself lacks a network or disk driver, choose the package under **Boot Images > Drivers**.

## Starting without network boot

- **Boot Images > Create Boot Media** makes one file that is both a CD image for virtual machines and an image for a USB stick (write it with a tool such as Rufus in DD mode).
  It contains no passwords. The computer still needs a wired connection to the site.
- **From the installed Windows:** choose *Start from* when you deploy. The agent downloads Windows PE and restarts into it once. Users see available ones in Software Center, with a warning.
  Required ones respect maintenance windows and announce the restart. BitLocker is suspended for that one start.

## Capturing an image

1. **Create Task Sequence > Build a reference computer and capture it** installs Windows and your applications on a computer or virtual machine and captures it at the end.
   *Capture a computer that is already set up* takes one with the agent as it is; deploy it to that computer only.
2. Sysprep removes what belongs to the one computer. It must not be in a domain. **Afterwards it starts like a new one, without the agent.**
3. The new image appears under **Operating System Images**. Its file is in the folder `captured` of the content sources. Distribute it, then use it like any other.

## Safeguards

- A required deployment that erases or captures names the computers and must be confirmed with their number. It is refused above a limit (25, in **Deployment Settings**).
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
- **"No driver for the network adapter":** make a driver package with the maker's network driver and choose it under **Boot Images > Drivers**.
- **It keeps starting from the USB stick:** the engine tells the firmware to start from the disk after the installation, so the stick can normally stay in. Some firmware ignores this, and the log may say that it did not work. Then remove the stick, or put the disk first in the firmware's boot order.
- **Sysprep fails while capturing:** the log names the reason. Usually it is an app from the Store that was installed or updated for one user only.
- **The task sequence fails:** the message stays on the screen for 5 minutes. The log is in the console; on an installed computer also in `C:\Program Files\OpenSite Agent\osd.log`.
- **The new Windows stops at "Why did my PC restart?" or a black screen:** the agent did not start during the first start of Windows, so nothing ended the first-run pages.
  Windows starts the agent a second time at the end of its setup, and after 30 minutes the agent ends pages that are stuck and restarts. Wait that long. If nothing happens, look for "OpenSite Agent" in the System event log and install the computer again.
- **An account "defaultuser0" exists for a short time:** Windows makes it for its first-run pages. The agent ends them, restarts once and deletes the account.
- **Allow a command prompt after a failure** in Deployment Settings helps while testing.

Not built: WMI conditions.
