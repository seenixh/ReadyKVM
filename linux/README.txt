Ready KVM for Linux
===================

One mouse and keyboard for all your PCs, Linux and Windows, with a shared clipboard. Push the pointer past
the edge of this PC's screen and it moves to the PC beside it; other PCs can move onto this one the same way.
Works on Ubuntu, Debian, Arch, SteamOS (desktop mode) and similar 64-bit systems, with X11 or Wayland
(KDE Plasma, GNOME 45 or later, Sway, Hyprland). On GNOME, when Ready KVM starts, GNOME asks whether it may
use the mouse and keyboard at the screen's edges: allow it. Depending on the GNOME version, it asks once or
at each login.

In a virtual machine with GNOME, the VM must send the mouse's movement rather than where the pointer is, or
the pointer slides out of the VM's window instead of pushing past the edge:
  VMware Workstation: Edit > Preferences > Input > Optimize mouse for games: Always (Ctrl+Alt gives the
                      mouse back to your PC)
  VirtualBox:         turn off Input > Mouse Integration in the VM's window (Host key+I)
  QEMU/KVM:           remove the VM's Tablet input device (in virt-manager)

Install
  sh install.sh

Ready KVM is now in your app menu. Open it to see this PC's security key and what Ready KVM is doing
(or show the key in a terminal: readykvm key).

PCs that use the same key connect by themselves. To pair with a PC that uses another key, open Devices in
Ready KVM on either PC, click Pair on the other PC and enter the key shown on it. Then drag the PCs in the
layout (under Devices, on any of them) to where they sit on your desk.

Commands
  readykvm gui             open Ready KVM's window (same as the app menu)
  readykvm status          what Ready KVM is doing, and which PCs it sees
  readykvm key             show or change the security key
  readykvm name            show or change the name other PCs see
  readykvm screen          fix the screen size if the pointer lands in the wrong place
  readykvm update          install the latest version (the window's Settings page does this too)
  readykvm logs            save the logs in one file to send with a problem (personal details are masked)
  systemctl --user restart readykvm     restart the background service
  journalctl --user -u readykvm         the service's messages

Uninstall
  sh install.sh --uninstall

More: https://github.com/seenixh/ReadyKVM
