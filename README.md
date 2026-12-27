# Ready KVM

**[Download the latest installer](https://github.com/seenixh/ReadyKVM/releases/latest)**

Share one keyboard and mouse across your Windows PCs. Push the pointer past the edge of one screen
and it moves to the PC next to it. Ready KVM covers what Mouse Without Borders does, with a modern
Windows 11 (Fluent) interface and more:

- **Ideal for Windows and Steam Deck users.** Share one keyboard and mouse between your Windows PCs and
  your Steam Deck (in desktop mode).
- **Trusted network pairing.** On networks you mark as trusted, PCs find each other with no key.
  You approve each new PC once, after checking that both screens show the same code.
- **Auto-disable.** Add apps or games to a list. Sharing pauses on that PC while one of them runs and
  comes back when it closes.
- **Clipboard and file sharing.** Copy and paste text, formatted text, images and files between PCs,
  or drag files across the screen edge.

Linux PCs can join too (Ubuntu, Debian, Arch, SteamOS desktop mode and similar). Their own mouse and keyboard
can control your other PCs, Windows or Linux, and other PCs can control them; a setup of only Linux PCs
works too. See [Linux](#linux).

## Screenshots

**Windows.** The *Devices* page on a gaming PC with a work laptop to its left and a Steam Deck to its right.
Drag the PCs into the places they sit on your desk.

![Ready KVM's Devices page on Windows: three PCs side by side in the layout, and the two other PCs connected](docs/images/devices-windows.png)

**Linux (Steam Deck).** The same desk from the Steam Deck: the Linux window has the same layout and controls.

![Ready KVM's Devices page on Linux: the same three PCs in the layout, this PC's details and the other PCs](docs/images/devices-linux.png)

## Features

| Area | What it does |
| --- | --- |
| Layout | Grid of up to 4 × 3 PCs. You drag tiles to arrange them, wrap-around is optional, and each PC can have any number of monitors. |
| Switching | Pointer crosses at screen edges. *Resistance at the screen edge* keeps it from switching when you only brush past an edge: *Light* (the default) lets any real push through right away, *Firm* takes a harder push, *Off* switches at a touch, and a push that goes on always gets through. An optional guard holds it at the corners, whose size you choose. Keys and buttons are always released on the PC that received the press, so nothing gets stuck. |
| Shortcuts | `Ctrl+Alt+Home` brings the pointer back. `Ctrl+Alt+F1…F4` jumps to PC 1–4. `Ctrl+Alt+P` pauses or resumes sharing. |
| Clipboard | Text, RTF and HTML are pushed to every PC immediately. Images (up to 24 MB) go only when no text was copied with them. Copied **files and folders** are pulled when the pointer arrives on a PC, then pasted from File Explorer; a small window shows how far a longer copy is, with *Cancel*. What a password manager marks as private stays on the PC where it was copied (*Keep copied passwords on this PC*). |
| Drag & drop | Drag files from Explorer or the desktop across the edge and drop them anywhere on the other PC. If you let go before the copy finishes, the files go to `Downloads\Ready KVM`. |
| Trusted network | When it's on, PCs on a trusted network that also have it on find each other without a key. It makes no difference whether Windows treats the network as Public or Private; for a Public one, Ready KVM first asks whether it's your own. Managed (domain) networks can't be trusted. Ready KVM identifies networks by their Windows network profile. |
| Approval | A new PC arriving over the trusted network must be approved on each PC once. Both PCs show the same 6-digit code. Approved PCs are listed under *Network & security* and can be removed. |
| Identity keys | Each PC has its own identity key and proves it on every connection. An approved PC can't be impersonated by a device that copies its name or ID. |
| Security key | The default pairing method. Each PC has a key, and *Pair* on *Devices* takes the other PC's key. This PC remembers that key for that PC only, so PCs with different keys can all be paired, and its own key doesn't change. When you type a key, its dashes show from the start and the capitals are put in for you. Keys are stored encrypted with Windows DPAPI. |
| Disconnect | *Disconnect* on *Devices* (in a PC's ⋯ menu on Windows) keeps both PCs apart, even after a restart, until either one clicks *Reconnect*. They stay paired. |
| Auto-disable | Each rule triggers *while running* or *while focused*. While paused, Ready KVM removes its input hooks on that PC, which helps with anti-cheat, and the other PCs skip it. |
| Updates | About once a day (a minute after it starts, then every 20 hours; *Check for updates automatically* turns that off), and from *Check for updates* on *Settings → Updates and source code*, Ready KVM asks GitHub for the latest release. Nothing about you or your PCs is sent. A new version shows there with its notes and *Download and install*, *Release page* and *Skip this version*; the notification area mentions it once. Updates install **only when you click** *Download and install*, because Setup needs administrator rights. While another PC is using this one, your keyboard and mouse are on another PC, or files are being copied, a window first **warns that the connection will be lost** for about a minute and asks whether to go ahead. The installer is downloaded from this repository's releases and checked (its size, the SHA-256 published next to it and the one GitHub reports, that it's Ready KVM's installer, and that it's newer). Windows asks for administrator approval, then Ready KVM closes, Setup installs with only its progress showing (keeping the choices made at the last install), and Ready KVM opens again on the Updates card and says once whether the update went in, and why not if it didn't. |
| Lock screen and admin windows | When a PC is locked, your other PCs can still move to it and type on its lock screen, for example to enter your PIN. They can also use its UAC prompts (*Do you want to allow this app to make changes to your device?*) and windows running as administrator, such as an admin terminal. This needs the small *Ready KVM input helper* service, which the installer adds. *Settings* turns it off and on. |
| Sleeping PCs | A PC that goes to sleep says so, shows as *Asleep* on the others and connects again when it wakes. Wake it by pushing the pointer towards it, with its `Ctrl+Alt+F1…F4` shortcut, or with *Wake* on *Devices*, then use its lock screen as usual. Its network adapter must allow Wake-on-LAN (see [Waking a sleeping PC](#waking-a-sleeping-pc)). |
| Lock together | Lock the PC you're sitting at (`Windows key + L`) and your other PCs lock too; *Lock all PCs* in the notification-area menu does the same. It doesn't happen when a PC locks itself after a while, goes to sleep, or is locked from another PC. *Lock all PCs together* in *Settings* turns it off. |
| Problems and logs | Ready KVM keeps a log of errors, crashes, connections and updates. *Save logs…* asks where to save them and puts them all in one text file; *Report a problem…* also opens a new GitHub issue to attach it to. Personal details are masked before anything is written: user names and home folders, the names of PCs, networks and files, email, IP and hardware addresses, and IDs. |
| Settings | Its cards (*General*, *Pointer and keyboard*, *Sleeping and locking*, *Updates and source code*, *Problems and logs*, *About this PC*) scroll beside a list of them that follows the scrolling and goes to the one clicked. *Find a setting* above the list (`Ctrl+F`) finds a setting by the words on it, in its description or its shortcuts, and lights it up when you go to it. In a narrow window the list makes way for the cards. |
| Other | Notification-area icon, start with Windows, notifications, light/dark theme, and blocking specific PCs. |

## Linux

Ready KVM also runs on Linux: Ubuntu, Debian, Arch, Fedora, SteamOS (desktop mode) and similar 64-bit
(x86_64) systems, on X11 or Wayland. A Linux PC works like a Windows one: its mouse and keyboard can move onto
your other PCs, theirs can move onto it, and the clipboard is shared. It works with Windows PCs, with other
Linux PCs, or both.

**Install.** Download `ReadyKVM-<version>-linux-x64.tar.gz` from the
[latest release](https://github.com/seenixh/ReadyKVM/releases/latest), then in a terminal:

```sh
tar -xzf ReadyKVM-*-linux-x64.tar.gz
cd ReadyKVM-*-linux-x64
sh install.sh
```

The installer runs as your user, so it also works on SteamOS's read-only system. It:

- puts the `readykvm` command in `~/.local/bin` (the program is in `~/.local/share/readykvm` and needs no .NET);
- adds **Ready KVM** to your app menu (it opens the window described below);
- adds a background service (`systemctl --user`) that starts Ready KVM when you log in to the desktop;
- asks for your password once if your user can't use `/dev/uinput` yet, and adds a udev rule
  (`/etc/udev/rules.d/60-readykvm-uinput.rules`) that lets whoever is using the PC use it. SteamOS already allows it;
- suggests `xclip` on X11 and GNOME desktops if no clipboard tool is installed. Other Wayland desktops, such
  as KDE Plasma (SteamOS's too), Sway and Hyprland, need nothing extra.

**Pair.** PCs that use the same security key connect by themselves. To pair with a PC that uses another key,
open Ready KVM's window on either PC, go to *Devices*, click *Pair* on the other PC and enter the key Ready
KVM shows on it (under *Security*, or `readykvm key` in a terminal). Each PC remembers the key for that PC
only, so you can pair several PCs, each with its own key, and nobody's key changes. A PC that isn't listed
(another network, or one that hides from broadcasts) can be added with *Connect by address*. If you turned
on Ubuntu's firewall, allow Ready KVM with `sudo ufw allow 51900/tcp && sudo ufw allow 51901/udp`.

**Arrange.** *Devices* shows the layout every PC shares: press on a PC's tile, hold the button and drag it to
where that PC sits on your desk, add or remove rows and columns, and turn on wrap-around. Changes reach
the other PCs straight away, Windows ones included.

**Use this PC's mouse and keyboard.** Push the pointer past the screen edge that has another PC beside it in
the layout, and the mouse and keyboard move there; push past the other PC's edge to come back, or press
`Ctrl+Alt+Home`. `Ctrl+Alt+F1…F4` and `Ctrl+Alt+P` work as on Windows. How Ready KVM sees the pointer
depends on the desktop:

- **Wayland** (KDE Plasma, including SteamOS's desktop mode, Sway, Hyprland and other wlroots desktops):
  Ready KVM places an invisible strip one pixel thin along each screen edge that leads to another PC, as
  panels do, clear of the corners unless you allow switching there. When the pointer reaches it, the pointer
  is locked in place and hidden there, and its movement, the buttons, the wheel and the keyboard go to the
  other PC until it comes back. The desktop's own shortcuts (such as Alt+Tab) go to the other PC too, where
  the desktop allows that.
- **X11**: Ready KVM watches the pointer and keyboard (XInput 2) and takes them while the pointer is on
  another PC.
- **GNOME on Wayland** (GNOME 45 or later, such as Ubuntu 24.04 and newer): GNOME doesn't let apps place
  strips at the edges, so Ready KVM uses GNOME's input capture instead, as other mouse-sharing apps do. It
  asks GNOME to watch each screen edge that leads to another PC; when the pointer pushes against one, GNOME
  hands the mouse and keyboard to Ready KVM until the pointer comes back. When Ready KVM starts, GNOME asks
  whether it may do this: allow it (depending on the GNOME version, it asks once or at each login). If you
  said no, turn *Control other PCs* off and on in *Settings* to be asked again. GNOME 44 and older don't
  have input capture; choose *GNOME on Xorg* when you log in there.

  **In a virtual machine**, GNOME only notices the pointer pushed past an edge when the VM sends the mouse's
  movement rather than where the pointer is. Otherwise the pointer stops at the edge and slides out of the
  VM's window. Ready KVM recognizes the common VMs and says what to change under *Devices*:
  - **VMware Workstation**: *Edit → Preferences → Input → Optimize mouse for games*: **Always**. Click in the
    VM to use it there; `Ctrl+Alt` gives the mouse back to your PC.
  - **VirtualBox**: turn off *Input → Mouse Integration* in the VM's window (Host key+I).
  - **QEMU/KVM** (virt-manager): remove the VM's *Tablet* input device, so it uses a plain mouse.

*Settings → Mouse and keyboard* turns this off, and sets whether the corners switch PCs and whether the
shortcuts work. Letters follow your keyboard layout (an AZERTY A arrives as A); other keys are sent by their
place on the keyboard, so the receiving PC's layout decides what they type.

**The window.** Ready KVM in the app menu (`readykvm gui`) shows what Ready KVM is doing and changes its
settings, much like the Windows app: *Devices* (the layout, this PC's name, address and screen, and the
other PCs, with pairing), *Clipboard & files* (what's shared, size limits, where received files go),
*Security* (the key, paired and blocked PCs) and *Settings* (starting at login, notifications, this PC's
mouse and keyboard, sleeping and locking, updates, the screen layout, and problems and logs). It follows the
desktop's light or dark mode. The window is only a view: Ready KVM keeps running in the background while it's
closed, and it talks to the background service over a socket in `~/.config/readykvm` that only your user can open.

**Sleeping and locking.** A Linux PC tells the others when it goes to sleep (through systemd-logind), and can wake
them and be woken like a Windows PC. On GNOME, wake a PC with *Wake* or its shortcut. When you lock one of your
Windows PCs yourself, the Linux PC's screen locks too, if its desktop has a lock screen; locking the Linux PC
doesn't lock the others.

**Updates.** As on Windows, Ready KVM checks GitHub about once a day (you can turn that off), mentions a new
version once, and installs it only when you say so: *Download and install* under *Settings*, or
`readykvm update`. In the middle of using your PCs it warns that the connection will be lost for a few seconds,
and asks first (`readykvm update --now` doesn't ask). The updater downloads the Linux package from this repository's
releases, checks its size and the SHA-256 checksum GitHub publishes, and runs its `install.sh --update`, which
replaces the program and restarts the service without asking for a password. Settings and paired PCs are kept.

| Command | Purpose |
| --- | --- |
| `readykvm gui` | Open the window (the app menu entry does the same). |
| `readykvm status` | This PC's name, key, address and screen, the PCs it sees, and recent activity. |
| `readykvm key [KEY \| new]` | Show the security key, use another PC's key, or make a new one. |
| `readykvm name [NAME \| --reset]` | Show or change the name other PCs see. |
| `readykvm screen [SIZE \| auto]` | Set the screen layout if the pointer lands in the wrong place, e.g. `readykvm screen 2560x1440+0+0 1920x1080+2560+0`. |
| `readykvm update [--check \| --now]` | Install the latest version (or just check for one, or don't ask first while PCs are in use). |
| `readykvm logs [FILE]` | Save the logs to one file, with personal details masked. |
| `readykvm` | Run in the terminal instead (stop the service first: `systemctl --user stop readykvm`). |

Settings and logs are in `~/.config/readykvm`. Only your user can open that folder, which is what protects
the security key there (Linux has no DPAPI). The service's messages: `journalctl --user -u readykvm`.
To remove Ready KVM: `sh install.sh --uninstall`.

**How it works.** Input from other PCs arrives through two virtual devices made with the kernel's `uinput`:
an absolute pointer (like a virtual machine's tablet mouse, so the pointer lands exactly where the other PC
says) and a keyboard. The desktop treats them as hardware, so they work on X11 and Wayland and on the lock
screen. Keys are sent as physical key positions, so the Linux PC applies its own keyboard layout. The
screen layout comes from the X server (Xwayland on Wayland desktops), else from the kernel.

**What works:** controlling other PCs and being controlled: pointer, buttons, scrolling and keys; the clipboard both ways, with text, images and copied
files (files paste in the file manager); files dragged onto the Linux PC are saved to `~/Downloads/Ready KVM`.
On Wayland desktops that let background apps use the clipboard (KDE Plasma and SteamOS, Sway, Hyprland),
Ready KVM uses it directly through Wayland's data-control protocol and needs no other program. GNOME doesn't
allow that, so there it uses `xclip` through Xwayland, as on X11 desktops. Without any of these, KDE's own
clipboard service still shares text, and files copied in Dolphin. `readykvm status` shows what the
clipboard holds, or why it can't be read.

**Not yet:**

- While another PC controls a Linux PC, using the Linux PC's own mouse takes control back only on X11, or on
  Wayland when it reaches a watched edge. Otherwise move the pointer back from the other PC, or press
  `Ctrl+Alt+Home` there.
- On Wayland, the shortcuts work while the pointer is on another PC, and crossing an edge with a mouse button
  held down doesn't switch PCs (so no dragging files across from Linux).
- On X11, the shortcuts also reach the app you're using on the Linux PC.
- Pairing uses the security key only; trusted-network pairing isn't available on Linux.
- No drag & drop from Linux.
- The window needs an X11 display (Xwayland on Wayland desktops, which they all include).
- Steam Deck Game Mode is untested; use Desktop Mode.

## Build and run

Requirements: Windows 10/11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build ReadyKvm.slnx
dotnet test ReadyKvm.slnx
.\src\ReadyKvm.App\bin\Debug\net10.0-windows\ReadyKVM.exe
```

GitHub builds everything and runs the tests on every push (`.github/workflows/tests.yml`).

### Installer

The installer is the easiest way to put Ready KVM on your PCs. It needs [Inno Setup 6](https://jrsoftware.org/isinfo.php)
to build:

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

This publishes a self-contained build, so target PCs don't need .NET, and writes
`installer\Output\ReadyKVM-Setup-<version>.exe` and its `.sha256`. The version comes from `src\ReadyKvm.App\ReadyKvm.App.csproj`.
The installer:

- installs to `Program Files\Ready KVM` and adds a Start menu shortcut, plus a desktop shortcut if you want one;
- lets Ready KVM through **Windows Firewall**, so you don't get firewall prompts. On networks Windows treats as Public,
  only devices on the same local network are let through;
- can make Ready KVM **start when you sign in**. This is the same setting as *Start with Windows* inside
  the app;
- installs the **input helper** service, so your other PCs can use this PC's lock screen, UAC prompts and
  windows running as administrator. Turn it off (or on again) under *Settings* in Ready KVM; Windows asks for
  permission, and updates keep your choice;
- closes a running copy during upgrades, and keeps your settings, pairings and approvals. Started by *Download and
  install* (`/UPDATE=click /UPDATEPID=<pid>`), it asks Ready KVM to close only once it has its administrator rights
  (so a declined prompt leaves Ready KVM running), and opens it again afterwards with `--after-update`, also when
  the update didn't go in. Versions before 0.9.0 run it with `/CLOSEAPPLICATIONS /relaunch=yes`, which still works;
- removes the firewall rule and the startup entry when you uninstall. Your settings in
  `%LOCALAPPDATA%\Ready KVM` are kept.

Without the installer, you can copy a published folder to your other PCs instead:

```powershell
dotnet publish src/ReadyKvm.App -c Release -r win-x64 --self-contained -o publish
```

### Linux package

```powershell
powershell -ExecutionPolicy Bypass -File linux\build-package.ps1
```

This publishes a self-contained single-file `readykvm` for linux-x64 and packs it with the two native
libraries its window draws with (`libSkiaSharp.so`, `libHarfBuzzSharp.so`), `install.sh`, the service file,
the app menu entry and icons, and a short readme into `linux\Output\ReadyKVM-<version>-linux-x64.tar.gz`, with Linux file
permissions set. It builds on Windows; no Linux PC is needed.

### Releasing a new version

1. Raise `<Version>` in the `.csproj` files of `ReadyKvm.App`, `ReadyKvm.Core`, `ReadyKvm.Windows` and `ReadyKvm.Linux`.
2. Build the installer with `installer\build-installer.ps1` and the Linux package with `linux\build-package.ps1`.
3. On GitHub, create a release tagged `vX.Y.Z` (for example `v0.4.0`) and attach `ReadyKVM-Setup-X.Y.Z.exe`,
   `ReadyKVM-Setup-X.Y.Z.exe.sha256` and `ReadyKVM-X.Y.Z-linux-x64.tar.gz`.

Installed copies find the release on their next update check. The check needs the `v` tag format and an
installer asset whose name starts with `ReadyKVM-Setup` (with its `.sha256` from 0.9.0 on).

To try an update without touching the installed Ready KVM, build test installers with
`ISCC.exe /DTestDir=<folder> /DAppVersion=X.Y.Z /DSourceDir=<published folder> installer\ReadyKVM.iss`
(add `/DTestFail` or `/DTestQuit` for an update that doesn't go in). They install into `<folder>\app` only, without
administrator rights. Run that copy with `--profile NAME --local-only` and other ports, and point it at a test
release with `READYKVM_UPDATE_URL` (a copy with a profile that isn't running as administrator only):
`READYKVM_TEST_QUICK=1` checks after 3 seconds, and `READYKVM_TEST_ACTION` (`install`, `skip`, `render:<file.png>`)
or, in the copy Setup opens again, `READYKVM_TEST_AFTER` takes a step after the first check.

### First-time setup

1. Run Ready KVM on every PC. If you didn't use the installer, Windows Firewall asks the first time
   whether to allow it. Allow it for the type of network you're on, public or private. To create the rule yourself,
   run this in an administrator PowerShell:
   ```powershell
   New-NetFirewallRule -DisplayName "Ready KVM" -Direction Inbound -Program "C:\path\to\ReadyKVM.exe" -Profile Private,Public -RemoteAddress LocalSubnet -Action Allow
   ```
   Ready KVM uses TCP **51900** for connections and UDP **51901** to find other PCs.
2. Pair the PCs. Use either method:
   - **Trusted network:** on each PC, open *Network & security*, turn on *Pair automatically on trusted
     networks*, and click *Trust this network*. The PCs find each other and each one asks you to approve
     the other. Check that both show the same code, then click *Allow* on both.
   - **Security key:** on one PC, copy the key from *Network & security*. On the other PCs, click
     *Pair* next to that PC under *Devices* and enter the key. Each PC remembers the key it paired
     with, so PCs whose keys differ can all be paired.
3. On *Devices*, drag the tiles so they match where the PCs sit on your desk.

### Waking a sleeping PC

Ready KVM wakes a PC with Wake-on-LAN, which that PC's network adapter has to allow:

- in its BIOS or UEFI settings, turn on *Wake on LAN* (some call it *Power on by PCI-E*);
- in Windows, open *Device Manager → Network adapters →* your adapter: on *Power Management*, allow the device to
  wake the computer, and on *Advanced*, turn on *Wake on Magic Packet* if it's listed.

It works for most PCs on a network cable and few on Wi-Fi. Both PCs need Ready KVM 0.10.0, must have been connected
once, and must be on the same local network. Pushing the pointer wakes a PC that said it was going to sleep, when no
other PC lies beyond it; *Wake* and the shortcut also try a PC that is just offline.

### Command-line options

| Option | Purpose |
| --- | --- |
| `--minimized` | Start in the notification area. |
| `--profile NAME` | Use a separate set of settings, so two copies can run side by side. |
| `--port N` / `--discovery-port N` | Change the TCP and UDP ports. |
| `--local-only` | Accept connections from this PC only and skip LAN discovery (for diagnostics). |
| `--page NAME` | Open on a page: `devices`, `sharing`, `autodisable`, `security` or `settings`. |
| `--after-update` | Used by Setup when it opens Ready KVM again after *Download and install*. |

A copy with `--profile` keeps its options in its environment (`READYKVM_PROFILE`, `READYKVM_LOCAL_ONLY`,
`READYKVM_PORT`, `READYKVM_DISCOVERY_PORT`), so the copy Setup opens again after an update is the same copy.

Settings, logs and temporary transfer files are in `%LOCALAPPDATA%\Ready KVM`.

**Upgrading from Glide** (this app's earlier name): the first time Ready KVM starts, it offers to close Glide
if it's running, because both use the same ports. It then moves your settings over from `%LOCALAPPDATA%\Glide`,
including pairings, approvals, layout and identity, and replaces Glide's start-with-Windows entry.

## How it works

```
src/ReadyKvm.Core      everything shared by Windows and Linux (plain .NET, no OS-specific code)
  Engine/KvmEngine      input switching: edge detection, forwarding, replay, drag & drop handoff
  Platform/IPlatform    what each OS provides: input capture and replay, monitors, networks, secret storage
  Geometry/, Layout/    pure logic for pointer movement across monitors and the PC grid
  Net/                  UDP discovery, TCP connections with priority queues, PeerManager
  Security/             handshake and encryption
  Protocol/             binary wire messages
  Transfer/             pull-based file transfer used by clipboard and drag & drop
  Clipboard/            clipboard sync logic
  AutoDisable/          process watcher for the auto-disable list
  Trust/                trusted-network rules
  Diagnostics/          the log, the masking of personal details, and the saved report
  ReadyKvmHost.cs          wires everything together
src/ReadyKvm.Windows   Windows platform: low-level hooks (WH_MOUSE_LL / WH_KEYBOARD_LL), SendInput,
                       monitors, DPAPI, network profiles (Network List Manager), input helper, and the
                       Updates card's checks, download and Setup (Updates/)
src/ReadyKvm.App       WPF app: Fluent UI, tray icon, clipboard access, overlay windows
src/ReadyKvm.Linux     the readykvm command: uinput virtual devices, key mapping, XRandR monitors, Wayland clipboard,
                       this PC's own mouse and keyboard (Input/Capture: Wayland edge strips, GNOME's input
                       capture portal with an EI receiver, X11 XInput 2),
                       the control socket, the updater, and the window (Avalonia, in Gui/)
linux/                 Linux installer, systemd user service, app menu entry and package script
docs/images/           the screenshots in this README (the Linux one is drawn by the tests, with
                       READYKVM_SCREENSHOTS set: devices-readme.png)
tests/ReadyKvm.Core.Tests  377 unit and loopback integration tests (the Linux window's pages are drawn off-screen,
                       the Wayland edge capture runs against a pretend Wayland desktop, and the GNOME capture
                       against a pretend input capture portal and EI server)
```

**Controller model.** Whichever PC has the physical mouse and keyboard you're using is the controller.
When the pointer crosses an edge, the controller swallows local input, parks and hides its own
pointer, and sends the other PC absolute pointer positions and key events. The controller tracks the
remote pointer itself against that PC's monitor layout, so it also decides when the pointer moves on
to a third PC or comes back. If someone touches a controlled PC's own mouse or keyboard, that PC
takes control back.

**Drag & drop.** When the pointer leaves a PC with the left button held, Ready KVM puts an invisible drop
target under the pointer on the source PC. If files are being dragged, it reads their paths and cancels
the local drop. The receiving PC downloads the files to a staging folder while a small card follows
the pointer. When they arrive, it starts a real Windows drag with them, so you can drop into any app.

**Security.** Each connection runs an ephemeral P-256 ECDH exchange. Session keys come from HKDF, using
the pre-shared secret as salt, and are confirmed by both sides. All traffic is AES-256-GCM.

- **Identity.** Each PC also has a long-term ECDSA P-256 identity key, encrypted with DPAPI. It signs
  the handshake transcript on every connection, which proves it owns that key.
- **Security-key mode.** The secret is the shared key stretched with PBKDF2 (150k iterations), so only
  PCs that know the key can connect. These PCs are approved automatically and their identity key is
  remembered.
- **Trusted-network mode.** The secret is a fixed value, so the identity key carries the trust instead.
  - Traffic is still encrypted.
  - The first time a PC connects, each side has to approve it. The approval is pinned to its identity
    key.
  - Both PCs show a 6-digit code derived from both identity keys. A device in the middle would cause
    different codes.
  - A device that later presents an approved PC's ID with a different key is refused, and you get a
    warning.
- **Trusted networks.** Trusted mode only works on networks you trusted that Windows also treats as
  Private. It drops its connections when you leave that network.

Discovery broadcasts carry no secrets.

**Lock screen, UAC prompts and admin windows.** Windows turns away input from ordinary programs in three
places: the lock screen and UAC prompts, which it shows on a separate *secure desktop*, and windows running as
administrator. The installer therefore adds a Windows service, *Ready KVM input helper*, which runs as SYSTEM.
*Settings* removes it again (and adds it back), but only from a copy of Ready KVM in a folder that needs
administrator rights to change, such as Program Files, since the service runs that program file.

- **While you're signed in.** The service starts `ReadyKVM.exe --secure-agent` in your session when you sign
  in, and stops it when you sign out.
- **How input reaches it.** Ready KVM passes input from your other PCs to the helper over a local pipe
  (`LockScreen/`), and the helper sends it to whichever desktop is showing: yours, the lock screen or a UAC
  prompt. Without the helper, Ready KVM sends input itself, and those three places don't receive it.
- **What this allows.** Anyone using a PC you paired or approved can use this PC as if sitting at it,
  including answering its UAC prompts. Turn the helper off in *Settings* on PCs where you don't want that.
- **Safeguards:**
  - The helper only accepts a connection from the same `ReadyKVM.exe` file, running in the same session.
  - Its pipe is owned by SYSTEM, and only the signed-in user may connect.
  - Ready KVM checks that the pipe is owned by SYSTEM before sending anything. Another program can't pose
    as the helper to capture a PIN typed from another PC.

## Known limitations

- **Tested on a few PCs.** Ready KVM has been used between two Windows PCs, a Steam Deck and an Ubuntu virtual
  machine. The unit and loopback tests cover the protocol, encryption, pairing, file transfer, layout and
  geometry. Waking PCs and locking them together (new in 0.10.0) still need testing on real PCs.
- **The Linux version is new.** It has connected, paired and shared text, pictures and files both ways on
  SteamOS and an Ubuntu virtual machine, but is otherwise lightly tested. Controlling other PCs from Linux
  (0.7.0) has been tested against a pretend Wayland desktop and with simulated X11 input only so far, and
  GNOME's input capture (0.8.0) against a pretend portal and EI server, and from an Ubuntu 26.04 virtual
  machine to a Steam Deck. See
  [Linux](#linux) for what it can't do yet.
- With the installer's input helper, a PC's lock screen, UAC prompts and windows running as administrator
  can be used from your other PCs. These still can't be operated remotely:
  - `Ctrl+Alt+Del`, which Windows reserves. Most Windows 10/11 lock screens don't require it;
  - the sign-in screen after a restart, before anyone has signed in. Ready KVM starts when you sign in.

  Locking the PC whose mouse you're using brings the pointer home.
- Without the input helper (a copy outside Program Files, or the helper turned off in *Settings*), other PCs
  can't use this PC's lock screen, UAC prompts or windows running as administrator.
- Discovery uses IPv4 broadcast on the local subnet. For other subnets or VPNs, connect by name or IP
  on the *Devices* page.
- Not compatible with Mouse Without Borders. Ready KVM uses its own protocol and ports.
- Keep all PCs on the same version. 0.10.0 still connects to 0.9.0, but sleeping, waking and locking together need
  0.10.0 on both PCs.
- The installer isn't code-signed, so Windows SmartScreen may warn the first time you run it.
  Choose *More info → Run anyway*.
