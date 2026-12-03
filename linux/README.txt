Ready KVM for Linux
===================

Lets your Windows PCs running Ready KVM move their mouse onto this PC and type on it, with a shared
clipboard. Works on Ubuntu, Debian, Arch, SteamOS (desktop mode) and similar 64-bit systems, with X11 or
Wayland. This PC can't yet control the others with its own mouse and keyboard.

Install
  sh install.sh

Ready KVM is now in your app menu. Open it to see this PC's security key and what Ready KVM is doing
(or show the key in a terminal: readykvm key).

In Ready KVM on Windows, open Devices, click Pair on this PC and enter that key. Then drag its tile to
where this PC sits on your desk. Each Windows PC remembers the key it paired with, so you can pair
several Linux PCs, each with its own key.

Commands
  readykvm gui             open Ready KVM's window (same as the app menu)
  readykvm status          what Ready KVM is doing, and which PCs it sees
  readykvm key             show or change the security key
  readykvm name            show or change the name other PCs see
  readykvm screen          fix the screen size if the pointer lands in the wrong place
  readykvm update          install the latest version (the window's Settings page does this too)
  systemctl --user restart readykvm     restart the background service
  journalctl --user -u readykvm         the service's messages

Uninstall
  sh install.sh --uninstall

More: https://github.com/seenixh/ReadyKVM
