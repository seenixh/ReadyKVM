#!/bin/sh
# Installs Ready KVM for you (no system files except one permission rule, if needed):
#   - the "readykvm" command, in ~/.local/bin, and Ready KVM in your app menu
#   - a background service that starts Ready KVM whenever you log in to the desktop
# Run it as yourself, not with sudo:   sh install.sh
# Remove Ready KVM again with:          sh install.sh --uninstall
# Ready KVM's updater runs the new version's copy with --update: no questions, no password prompts.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
data_home="${XDG_DATA_HOME:-$HOME/.local/share}"
app_dir="$data_home/readykvm"
bin_dir="$HOME/.local/bin"
menu_file="$data_home/applications/readykvm.desktop"
icon_theme="$data_home/icons/hicolor"
icon_sizes="16 22 24 32 48 64 128 256"
icon_dirs="$icon_theme/scalable/apps"
for size in $icon_sizes; do icon_dirs="$icon_dirs $icon_theme/${size}x${size}/apps"; done
unit_dir="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
unit=readykvm.service
rule_file=/etc/udev/rules.d/60-readykvm-uinput.rules
module_file=/etc/modules-load.d/readykvm-uinput.conf
rule='KERNEL=="uinput", SUBSYSTEM=="misc", TAG+="uaccess", OPTIONS+="static_node=uinput"'

say() { printf '%s\n' "$*"; }
has() { command -v "$1" >/dev/null 2>&1; }
user_systemd() { has systemctl && systemctl --user show-environment >/dev/null 2>&1; }
refresh_menu() {
    if has update-desktop-database; then update-desktop-database "$data_home/applications" >/dev/null 2>&1 || true; fi
    if [ -d "$icon_theme" ]; then
        touch "$icon_theme" # icon caches notice new icons by the folder's time
        if has gtk-update-icon-cache; then gtk-update-icon-cache -q -t "$icon_theme" >/dev/null 2>&1 || true; fi
    fi
    # KDE Plasma (SteamOS too) keeps its own menu cache, and its panel remembers icons it didn't find: rebuild
    # the one and tell the panel to look for icons again.
    for tool in kbuildsycoca6 kbuildsycoca5; do
        if has "$tool"; then "$tool" >/dev/null 2>&1 || true; break; fi
    done
    if has dbus-send; then
        dbus-send --session --type=signal /KIconLoader org.kde.KIconLoader.iconChanged int32:0 >/dev/null 2>&1 || true
    fi
}

# Ready KVM 0.8.2 and older could crash while being stopped: harmless, but the desktop showed a crash report (KDE
# did at every update). Those are ended outright instead; they save their settings as they change.
crashes_when_stopped() {
    installed_version=$("$app_dir/readykvm" version 2>/dev/null |
        sed -n 's/^Ready KVM \([0-9][0-9]*\)\.\([0-9][0-9]*\)\.\([0-9][0-9]*\).*/\1 \2 \3/p')
    [ -n "$installed_version" ] || return 1
    set -- $installed_version
    [ "$1" -eq 0 ] && { [ "$2" -lt 8 ] || { [ "$2" -eq 8 ] && [ "$3" -le 2 ]; }; }
}
stop_service() {
    user_systemd || return 0
    if systemctl --user is-active --quiet "$unit" && crashes_when_stopped; then
        systemctl --user kill --signal=SIGKILL "$unit" >/dev/null 2>&1 || true
    fi
    systemctl --user stop "$unit" >/dev/null 2>&1 || true
    systemctl --user reset-failed "$unit" >/dev/null 2>&1 || true
}

updating=false
if [ "${1:-}" = "--update" ]; then
    updating=true
fi

if [ "$(id -u)" -eq 0 ]; then
    say "Please run this as yourself, not as root or with sudo:  sh install.sh"
    say "(It asks for your password if it needs to change a system setting.)"
    exit 1
fi

# ---- uninstall ---------------------------------------------------------------------------------------------
if [ "${1:-}" = "--uninstall" ]; then
    stop_service
    if user_systemd; then
        systemctl --user disable "$unit" >/dev/null 2>&1 || true
    fi
    rm -f "$unit_dir/$unit" "$bin_dir/readykvm" "$menu_file"
    for dir in $icon_dirs; do rm -f "$dir/readykvm.png" "$dir/readykvm.svg"; done
    refresh_menu
    rm -rf "$app_dir"
    if user_systemd; then
        systemctl --user daemon-reload || true
    fi
    say "Ready KVM is removed."
    say "Your settings are still in ${XDG_CONFIG_HOME:-$HOME/.config}/readykvm (delete that folder to remove them too)."
    if [ -e "$rule_file" ]; then
        say "To also remove the virtual input permission:  sudo rm $rule_file $module_file"
    fi
    exit 0
fi

case "$(uname -m)" in
    x86_64 | amd64) ;;
    *)
        say "This build of Ready KVM is for 64-bit Intel and AMD PCs (x86_64), but this PC is $(uname -m)."
        exit 1
        ;;
esac

if [ ! -f "$here/readykvm" ]; then
    say "The readykvm program isn't next to this script. Unpack the whole download and run install.sh from there."
    exit 1
fi

# ---- program -----------------------------------------------------------------------------------------------
# Each file is copied next to its place and then renamed over it, so a running copy (the window, during an
# update) keeps working until it restarts.
put() { # put SOURCE TARGET MODE
    cp "$1" "$2.new"
    chmod "$3" "$2.new"
    mv -f "$2.new" "$2"
}

say "Installing Ready KVM..."
stop_service
mkdir -p "$app_dir" "$bin_dir" "$unit_dir" "$data_home/applications"
put "$here/readykvm" "$app_dir/readykvm" 755
for lib in "$here"/*.so; do
    if [ -f "$lib" ]; then put "$lib" "$app_dir/$(basename "$lib")" 644; fi
done
ln -sf "$app_dir/readykvm" "$bin_dir/readykvm"

# ---- app menu ----------------------------------------------------------------------------------------------
for dir in $icon_dirs; do mkdir -p "$dir"; done
if [ -f "$here/readykvm.png" ]; then put "$here/readykvm.png" "$icon_theme/256x256/apps/readykvm.png" 644; fi
if [ -f "$here/readykvm.svg" ]; then put "$here/readykvm.svg" "$icon_theme/scalable/apps/readykvm.svg" 644; fi
for size in $icon_sizes; do
    if [ -f "$here/readykvm-$size.png" ]; then
        put "$here/readykvm-$size.png" "$icon_theme/${size}x${size}/apps/readykvm.png" 644
    fi
done
if [ -f "$here/readykvm.desktop" ]; then
    sed "s|@BIN@|$app_dir/readykvm|g" "$here/readykvm.desktop" >"$menu_file.new"
    chmod 644 "$menu_file.new"
    mv -f "$menu_file.new" "$menu_file"
fi
refresh_menu

# ---- permission for the virtual mouse and keyboard ---------------------------------------------------------
# Other PCs' input arrives through /dev/uinput. Many systems (including SteamOS, through Steam) already let the
# logged-in user use it; otherwise a udev rule grants it to whoever is using this PC's screen.
if [ ! -w /dev/uinput ] && [ "$updating" = true ]; then
    say "Note: Ready KVM can't use /dev/uinput yet. Run install.sh from a terminal to add that permission."
elif [ ! -w /dev/uinput ]; then
    say ""
    say "Ready KVM needs permission to add a virtual mouse and keyboard, so other PCs can control this one."
    rule_added=false
    if has sudo; then
        say "Adding that permission now. Enter your password if asked."
        if printf '%s\n' "$rule" | sudo tee "$rule_file" >/dev/null; then
            rule_added=true
            printf 'uinput\n' | sudo tee "$module_file" >/dev/null || true
            sudo modprobe uinput 2>/dev/null || true
            sudo udevadm control --reload-rules 2>/dev/null || true
            sudo udevadm trigger --action=change --subsystem-match=misc --sysname-match=uinput 2>/dev/null || true
            sleep 1
        fi
    fi

    if [ -w /dev/uinput ]; then
        say "Permission added."
    elif [ "$rule_added" = true ]; then
        say "Permission added. Log out and back in (or restart this PC) for it to take effect."
    else
        say "Couldn't add it. If this PC has no password yet (as on a Steam Deck), set one with 'passwd',"
        say "then run this installer again. Or add this line to $rule_file yourself:"
        say "  $rule"
    fi
fi

# ---- clipboard tools ---------------------------------------------------------------------------------------
# On Wayland desktops other than GNOME (KDE Plasma and SteamOS, Sway, Hyprland...), Ready KVM uses the
# desktop's clipboard directly. GNOME and X11 desktops need xclip.
case "${XDG_CURRENT_DESKTOP:-}" in
    *GNOME* | *gnome*) needs_tool=true ;;
    *) if [ -n "${WAYLAND_DISPLAY:-}" ]; then needs_tool=false; else needs_tool=true; fi ;;
esac
if [ "$updating" = false ] && $needs_tool && ! has xclip && ! has xsel && ! has wl-copy; then
    os_id=$(. /etc/os-release 2>/dev/null && printf '%s' "${ID:-}")
    want=xclip
    install_cmd=""
    if [ "$os_id" != steamos ]; then
        if has apt-get; then install_cmd="sudo apt install $want"
        elif has pacman; then install_cmd="sudo pacman -S $want"
        elif has dnf; then install_cmd="sudo dnf install $want"
        elif has zypper; then install_cmd="sudo zypper install $want"
        fi
    fi
    say ""
    case "${XDG_CURRENT_DESKTOP:-}" in
        *KDE*) say "Copied text will be shared through KDE's clipboard. For pictures and files too, install $want${install_cmd:+:  $install_cmd}" ;;
        *) say "To share the clipboard with your other PCs, install $want${install_cmd:+:  $install_cmd}" ;;
    esac
fi

# ---- background service ------------------------------------------------------------------------------------
started=false
if user_systemd; then
    sed "s|@BIN@|$app_dir/readykvm|g" "$here/readykvm.service" >"$unit_dir/$unit"
    # Make sure the service can reach this desktop session (most desktops share this with services already).
    for name in DISPLAY WAYLAND_DISPLAY XAUTHORITY XDG_CURRENT_DESKTOP XDG_SESSION_TYPE; do
        eval "value=\${$name:-}"
        if [ -n "$value" ]; then
            systemctl --user import-environment "$name" 2>/dev/null || true
        fi
    done
    systemctl --user daemon-reload
    systemctl --user enable "$unit" >/dev/null 2>&1 || true
    systemctl --user restart "$unit" || true
    sleep 2
    if systemctl --user is-active --quiet "$unit"; then
        started=true
    fi
fi

if [ "$updating" = true ]; then
    if [ "$started" = true ]; then
        say "Ready KVM is updated and running."
    else
        say "Ready KVM is updated, but the background service didn't start: journalctl --user -u readykvm says why."
    fi
    exit 0
fi

say ""
if [ "$started" = true ]; then
    say "Ready KVM is installed and running. It starts by itself whenever you log in."
else
    say "Ready KVM is installed, but couldn't start in the background. Run 'readykvm' in a terminal to use it,"
    say "and 'journalctl --user -u readykvm' to see why the service didn't start."
fi
say ""
"$app_dir/readykvm" status || true
say ""
say "Next:"
say "  1. In Ready KVM on Windows, open Devices, click Pair on this PC, and enter its security key"
say "     (shown above; 'readykvm key' shows it again, and so does Ready KVM in your app menu)."
say "  2. Drag this PC's tile to where it sits on your desk."
if has ufw; then
    say "  If you turned on Ubuntu's firewall (sudo ufw status), let Ready KVM through:"
    say "       sudo ufw allow 51900/tcp && sudo ufw allow 51901/udp"
fi
case ":$PATH:" in
    *":$bin_dir:"*) ;;
    *) say "  ($bin_dir isn't on your PATH until you log in again; until then use $bin_dir/readykvm)" ;;
esac
