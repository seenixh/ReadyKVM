# Ready KVM

**[Download the latest installer](https://github.com/seenixh/ReadyKVM/releases/latest)**

Share one keyboard and mouse across your Windows PCs. Push the pointer past the edge of one screen
and it moves to the PC next to it. Ready KVM covers what Mouse Without Borders does, with a modern
Windows 11 (Fluent) interface and three additions:

- **Trusted network pairing.** On private networks you mark as trusted, PCs find each other with no key.
  You approve each new PC once, after checking that both screens show the same code.
- **Auto-disable.** Add apps or games to a list. Sharing pauses on that PC while one of them runs and
  comes back when it closes.
- **Clipboard and file sharing.** Copy and paste text, formatted text, images and files between PCs,
  or drag files across the screen edge.

## Features

| Area | What it does |
| --- | --- |
| Layout | Grid of up to 4 × 3 PCs. You drag tiles to arrange them, wrap-around is optional, and each PC can have any number of monitors. |
| Switching | Pointer crosses at screen edges, with an optional guard at the corners. Keys and buttons are always released on the PC that received the press, so nothing gets stuck. |
| Shortcuts | `Ctrl+Alt+Home` brings the pointer back. `Ctrl+Alt+F1…F4` jumps to PC 1–4. `Ctrl+Alt+P` pauses or resumes sharing. |
| Clipboard | Text, RTF and HTML are pushed to every PC immediately. Images (up to 24 MB) go only when no text was copied with them. Copied **files and folders** are pulled when the pointer arrives on a PC, then pasted from File Explorer. |
| Drag & drop | Drag files from Explorer or the desktop across the edge and drop them anywhere on the other PC. If you let go before the copy finishes, the files go to `Downloads\Ready KVM`. |
| Trusted network | When it's on, PCs on a trusted network that also have it on find each other without a key. Only networks Windows treats as **Private** can be trusted. Ready KVM identifies networks by their Windows network profile. |
| Approval | A new PC arriving over the trusted network must be approved on each PC once. Both PCs show the same 6-digit code. Approved PCs are listed under *Network & security* and can be removed. |
| Identity keys | Each PC has its own identity key and proves it on every connection. An approved PC can't be impersonated by a device that copies its name or ID. |
| Security key | A key shared by all PCs is the default pairing method. It's stored encrypted with Windows DPAPI. |
| Auto-disable | Each rule triggers *while running* or *while focused*. While paused, Ready KVM removes its input hooks on that PC, which helps with anti-cheat, and the other PCs skip it. |
| Updates | Twice a day, and from *Settings → Check for updates*, Ready KVM asks GitHub for the latest release. Nothing about you or your PCs is sent. When a newer version exists, *Download and install* fetches the installer from this repository's releases, checks its SHA-256 against the one GitHub publishes, and runs it. |
| Lock screen | When a PC is locked, your other PCs can still move to it and type on its lock screen, for example to enter your PIN. This needs the small *Ready KVM lock screen helper* service, which the installer adds. |
| Other | Notification-area icon, start with Windows, notifications, light/dark theme, and blocking specific PCs. |

## Build and run

Requirements: Windows 10/11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet build ReadyKvm.slnx
dotnet test ReadyKvm.slnx
.\src\ReadyKvm.App\bin\Debug\net10.0-windows\ReadyKVM.exe
```

### Installer

The installer is the easiest way to put Ready KVM on your PCs. It needs [Inno Setup 6](https://jrsoftware.org/isinfo.php)
to build:

```powershell
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

This publishes a self-contained build, so target PCs don't need .NET, and writes
`installer\Output\ReadyKVM-Setup-<version>.exe`. The version comes from `src\ReadyKvm.App\ReadyKvm.App.csproj`.
The installer:

- installs to `Program Files\Ready KVM` and adds a Start menu shortcut, plus a desktop shortcut if you want one;
- adds a **Windows Firewall rule** for Private networks, with an optional checkbox for Public networks, so
  you don't get firewall prompts;
- can make Ready KVM **start when you sign in**. This is the same setting as *Start with Windows* inside
  the app;
- installs the **lock screen helper** service, so your other PCs can use this PC's lock screen. This option
  is on by default; untick it to leave it out;
- closes a running copy during upgrades, and keeps your settings, pairings and approvals;
- removes the firewall rule and the startup entry when you uninstall. Your settings in
  `%LOCALAPPDATA%\Ready KVM` are kept.

Without the installer, you can copy a published folder to your other PCs instead:

```powershell
dotnet publish src/ReadyKvm.App -c Release -r win-x64 --self-contained -o publish
```

### Releasing a new version

1. Raise `<Version>` in `src\ReadyKvm.App\ReadyKvm.App.csproj` and `src\ReadyKvm.Core\ReadyKvm.Core.csproj`.
2. Build the installer with `installer\build-installer.ps1`.
3. On GitHub, create a release tagged `vX.Y.Z` (for example `v0.4.0`) and attach `ReadyKVM-Setup-X.Y.Z.exe`.

Installed copies find the release on their next update check. The check needs the `v` tag format and an
installer asset whose name starts with `ReadyKVM-Setup`.

### First-time setup

1. Run Ready KVM on every PC. If you didn't use the installer, Windows Firewall asks the first time
   whether to allow it. Allow **private networks**. To create the rule yourself, run this in an
   administrator PowerShell:
   ```powershell
   New-NetFirewallRule -DisplayName "Ready KVM" -Direction Inbound -Program "C:\path\to\ReadyKVM.exe" -Profile Private -Action Allow
   ```
   Ready KVM uses TCP **51900** for connections and UDP **51901** to find other PCs.
2. Pair the PCs. Use either method:
   - **Trusted network:** make sure Windows treats the network as **Private** (Settings → Network &
     internet → your connection → Network profile type). Then on each PC, open *Network & security*,
     turn on *Pair automatically on trusted networks*, and click *Trust this network*. The PCs find each
     other and each one asks you to approve the other. Check that both show the same code, then click
     *Allow* on both.
   - **Security key:** on one PC, copy the key from *Network & security*. On the other PCs, click
     *Pair* next to that PC under *Devices* and enter the key.
3. On *Devices*, drag the tiles so they match where the PCs sit on your desk.

### Command-line options

| Option | Purpose |
| --- | --- |
| `--minimized` | Start in the notification area. |
| `--profile NAME` | Use a separate set of settings, so two copies can run side by side. |
| `--port N` / `--discovery-port N` | Change the TCP and UDP ports. |
| `--local-only` | Accept connections from this PC only and skip LAN discovery (for diagnostics). |
| `--page NAME` | Open on a page: `devices`, `sharing`, `autodisable`, `security` or `settings`. |

Settings, logs and temporary transfer files are in `%LOCALAPPDATA%\Ready KVM`.

**Upgrading from Glide** (this app's earlier name): the first time Ready KVM starts, it offers to close Glide
if it's running, because both use the same ports. It then moves your settings over from `%LOCALAPPDATA%\Glide`,
including pairings, approvals, layout and identity, and replaces Glide's start-with-Windows entry.

## How it works

```
src/ReadyKvm.Core      everything that isn't UI (no WPF dependency)
  Engine/KvmEngine      input switching: edge detection, forwarding, replay, drag & drop handoff
  Input/                low-level hooks (WH_MOUSE_LL / WH_KEYBOARD_LL), SendInput, monitor info
  Geometry/, Layout/    pure logic for pointer movement across monitors and the PC grid
  Net/                  UDP discovery, TCP connections with priority queues, PeerManager
  Security/             handshake and encryption
  Protocol/             binary wire messages
  Transfer/             pull-based file transfer used by clipboard and drag & drop
  Clipboard/            clipboard sync logic
  AutoDisable/          process watcher for the auto-disable list
  Trust/                current-network identification (Windows Network List Manager)
  ReadyKvmHost.cs          wires everything together
src/ReadyKvm.App       WPF app: Fluent UI, tray icon, clipboard access, overlay windows
tests/ReadyKvm.Core.Tests  112 unit and loopback integration tests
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

**Lock screen.** Windows shows the lock screen on a separate *secure desktop*, and ordinary programs can't
send input there. The installer therefore adds a Windows service, *Ready KVM lock screen helper*, which runs
as SYSTEM.

- **Only while locked.** When your session locks, the service starts `ReadyKVM.exe --secure-agent` on the lock
  screen, and stops it when you unlock. While the PC is unlocked, the service does nothing.
- **How input reaches it.** While the PC is locked, Ready KVM passes input from your other PCs to the helper
  over a local pipe (`LockScreen/`), and the helper sends it to the lock screen.
- **Safeguards:**
  - The helper only replays input while Windows reports the session as locked, so it can never act on UAC
    prompts or an unlocked desktop. It exits when the session unlocks.
  - It only accepts a connection from the same `ReadyKVM.exe` file, running in the same session.
  - Its pipe is owned by SYSTEM, and only the signed-in user may connect.
  - Ready KVM checks that the pipe is owned by SYSTEM before sending anything. Another program can't pose
    as the helper to capture a PIN typed from another PC.

## Known limitations

- **Tested on one PC only.** The unit and loopback tests cover the protocol, encryption, pairing,
  file transfer, layout and geometry, and the UI was checked by running it. Switching between real
  PCs, the drag & drop handoff and clipboard sync between machines still need testing on two or
  more PCs.
- With the installer's lock screen helper, a locked PC's lock screen can be used from your other PCs. These
  still can't be operated remotely:
  - UAC (administrator permission) prompts, which are left out on purpose;
  - `Ctrl+Alt+Del`, which Windows reserves. Most Windows 10/11 lock screens don't require it;
  - the sign-in screen after a restart, before anyone has signed in. Ready KVM starts when you sign in.

  Locking the PC whose mouse you're using brings the pointer home.
- A normal (non-admin) app can't control windows running as administrator. Run Ready KVM as administrator
  on the PCs where you need that.
- Discovery uses IPv4 broadcast on the local subnet. For other subnets or VPNs, connect by name or IP
  on the *Devices* page.
- Not compatible with Mouse Without Borders. Ready KVM uses its own protocol and ports.
- All PCs need the same Ready KVM version. 0.2 changed the connection protocol, so 0.1.x PCs can't connect to it.
- The installer isn't code-signed, so Windows SmartScreen may warn the first time you run it.
  Choose *More info → Run anyway*.
