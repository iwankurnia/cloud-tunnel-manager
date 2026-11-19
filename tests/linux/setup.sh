#!/bin/sh
# Prepares the container: virtual display, sshd with a key for root, a fake
# database on 3306 that answers one line, the stand-in gcloud in a folder whose
# name has a space, and the app's settings.
set -e
Xvfb :99 -screen 0 1280x1000x24 -nolisten tcp >/dev/null 2>&1 &
export HOME=/tmp/home
mkdir -p "$HOME/.ssh" "$HOME/.config/CloudTunnelManager" /run/sshd /root/.ssh "/opt/google cloud/bin"
ssh-keygen -q -t ed25519 -N '' -f "$HOME/.ssh/google_compute_engine"
cp "$HOME/.ssh/google_compute_engine.pub" /root/.ssh/authorized_keys
chmod 700 /root/.ssh; chmod 600 /root/.ssh/authorized_keys
ssh-keygen -A >/dev/null
/usr/sbin/sshd
socat TCP-LISTEN:3306,reuseaddr,fork SYSTEM:'echo hello-from-the-database' >/dev/null 2>&1 &
cp /work/fake-gcloud.sh "/opt/google cloud/bin/gcloud"
chmod +x "/opt/google cloud/bin/gcloud" /work/app/CloudTunnelManager /work/tests/TunnelTests /work/tests/fakessh
cat > "$HOME/.config/CloudTunnelManager/CloudTunnelManager.settings.json" <<'JSON'
{"GcloudPath":"/opt/google cloud/bin/gcloud","SshPath":"","AutoReconnect":true,"HideOnConnect":false,
 "Tunnels":[{"Id":"a1","Name":"Test bastion","Project":"test-project","Zone":"asia-southeast2-a","Instance":"test-bastion","LocalPort":3307,"RemoteHost":"127.0.0.1","RemotePort":3306},
            {"Id":"a2","Name":"Second tunnel","Project":"test-project","Zone":"asia-southeast2-a","Instance":"test-bastion","LocalPort":3308,"RemoteHost":"127.0.0.1","RemotePort":3306}]}
JSON
echo ready
