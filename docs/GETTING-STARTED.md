# Getting started

From nothing to a Windows installation over the network. Use a test network and a computer or virtual machine **that may be erased**.

## 1. What you need

| | |
|---|---|
| Site server | Ubuntu 24.04, Debian, a Red Hat family Linux or Windows, x64 or Arm64. 2 processor cores and 4 GB of memory |
| Disk | About 100 GB for a few images. A Windows ISO needs its own size twice: once as the uploaded file, once in the content library |
| Database | PostgreSQL 15 or later, on the same server or another |
| Address | A DNS name or fixed IP address that all computers can reach. It is hard to change later |
| Windows | A Windows 11 ISO file from Microsoft, and your own licences |
| Test computer | x64 with UEFI, at least 30 GB of disk, wired to the same network as the site server |

## 2. Install the site server

On Ubuntu:

    sudo apt install postgresql
    sudo -u postgres createuser --createdb --pwprompt opensite
    sudo apt install ./opensite-server_<version>_amd64.deb
    sudo cat /var/lib/opensite/setup-token.txt

Open `https://<server>:8643/`, accept the certificate warning, enter the setup code and follow the wizard. Other systems, ports and firewalls: [Install guide](INSTALL.md).

## 3. Add Windows

1. **Software Library > Operating Systems > Operating System Images > Add Operating System Image.**
2. Drag the Windows ISO from your PC into the window, or choose it. If the connection breaks, the upload goes on where it stopped.
3. On the page **Image**, tick **Also add Windows PE from this ISO as a boot image**. Then you need no second upload.
4. Keep the site server selected on the page **Distribution** and finish.

Wait until both images show **Ready** and **1 of 1**.

## 4. Add drivers, if the computer needs them

**Driver Packages > Create Driver Package.** Drag in a `.zip` file, or a folder with unpacked drivers. Enter the computer model so that it gets this package.
Virtual machines often need a network driver in Windows PE too: choose the package under **Boot Images > Drivers**.

## 5. Make a task sequence

**Task Sequences > Create Task Sequence.** Choose the boot image, the Windows image and its edition, and an administrator password.

## 6. Switch on network boot

**Administration > Distribution Points >** your server **> Properties > Start computers from the network (PXE)**. Your DHCP server stays as it is.
On Linux with a firewall, open UDP 67, 69 and 4011 and TCP 8646 first.

No network boot? Use **Boot Images > Create Boot Media** for a USB stick or a virtual CD.

## 7. Install the computer

1. **Assets and Compliance > Devices > Import Computer:** a name and the network address (MAC) of the test computer.
2. Put it in a new device collection.
3. **Task Sequences > Deploy** to that collection, as **Available**.
4. Start the computer from the network, press a key when it asks, and choose the task sequence. **Its disk is erased.**
5. Follow it under **Monitoring > Operating System Deployments**.

## Next

- Install the agent on computers you already have: [Agents and collections](DEVICES.md)
- Deploy software: [Applications](SOFTWARE.md)
- Before you rely on it: [checklist for real use](ADMIN.md#before-you-rely-on-it)
