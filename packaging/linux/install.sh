#!/bin/sh
# Puts Cloud Tunnel Manager in your user profile: no root, no packages.
#   ~/.local/bin/CloudTunnelManager            the program
#   ~/.local/share/applications/...desktop       the app-menu entry
#   ~/.local/share/icons/hicolor/256x256/apps/   the icon
# Run again to update; run with --uninstall to remove all three.
set -e
here=$(cd "$(dirname "$0")" && pwd)
bin="$HOME/.local/bin"
apps="$HOME/.local/share/applications"
icons="$HOME/.local/share/icons/hicolor/256x256/apps"

if [ "$1" = "--uninstall" ]; then
    rm -f "$bin/CloudTunnelManager" "$apps/cloud-tunnel-manager.desktop" "$icons/cloud-tunnel-manager.png"
    echo "Removed. Settings in ~/.config/CloudTunnelManager and the known_hosts file in ~/.local/share/CloudTunnelManager were left alone."
    exit 0
fi

mkdir -p "$bin" "$apps" "$icons"
install -m 755 "$here/CloudTunnelManager" "$bin/CloudTunnelManager"
install -m 644 "$here/cloud-tunnel-manager.png" "$icons/cloud-tunnel-manager.png"
sed "s|^Exec=.*|Exec=$bin/CloudTunnelManager|" "$here/cloud-tunnel-manager.desktop" > "$apps/cloud-tunnel-manager.desktop"
chmod 644 "$apps/cloud-tunnel-manager.desktop"
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database "$apps" 2>/dev/null || true
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -q "$HOME/.local/share/icons/hicolor" 2>/dev/null || true

echo "Installed. Find 'Cloud Tunnel Manager' in your app menu, or run: $bin/CloudTunnelManager"
case ":$PATH:" in *":$bin:"*) ;; *) echo "Note: $bin is not on your PATH; the app menu entry works regardless." ;; esac
