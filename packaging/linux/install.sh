#!/bin/sh
# Puts Cloud Tunnel Manager in your user profile: no root, no packages.
#   ~/.local/bin/CloudTunnelManager            the program (or in FOLDER, with --to FOLDER)
#   ~/.local/share/applications/...desktop       the app-menu entry
#   ~/.local/share/icons/hicolor/256x256/apps/   the icon
# Run again to update; run with --uninstall (and the same --to FOLDER) to remove all three.
set -e
usage() { echo "Usage: ./install.sh [--to FOLDER] [--uninstall]" >&2; exit 2; }
here=$(cd "$(dirname "$0")" && pwd)
bin="$HOME/.local/bin"
apps="$HOME/.local/share/applications"
icons="$HOME/.local/share/icons/hicolor/256x256/apps"

uninstall=no
while [ $# -gt 0 ]; do
    case "$1" in
        --uninstall) uninstall=yes ;;
        --to)
            [ -n "$2" ] || usage
            case "$2" in /*) bin="$2" ;; *) bin="$(pwd)/$2" ;; esac
            shift ;;
        *) usage ;;
    esac
    shift
done

if [ "$uninstall" = yes ]; then
    rm -f "$bin/CloudTunnelManager" "$apps/cloud-tunnel-manager.desktop" "$icons/cloud-tunnel-manager.png"
    echo "Removed. Settings in ~/.config/CloudTunnelManager and the known_hosts file in ~/.local/share/CloudTunnelManager were left alone."
    exit 0
fi

mkdir -p "$bin" "$apps" "$icons"
install -m 755 "$here/CloudTunnelManager" "$bin/CloudTunnelManager"
install -m 644 "$here/cloud-tunnel-manager.png" "$icons/cloud-tunnel-manager.png"
sed "s|^Exec=.*|Exec=\"$bin/CloudTunnelManager\"|" "$here/cloud-tunnel-manager.desktop" > "$apps/cloud-tunnel-manager.desktop"
chmod 644 "$apps/cloud-tunnel-manager.desktop"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$apps" 2>/dev/null || true
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -q "$HOME/.local/share/icons/hicolor" 2>/dev/null || true

echo "Installed. Find 'Cloud Tunnel Manager' in your app menu, or run: $bin/CloudTunnelManager"
case ":$PATH:" in *":$bin:"*) ;; *) echo "Note: $bin is not on your PATH; the app menu entry works regardless." ;; esac
