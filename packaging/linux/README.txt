Cloud Tunnel Manager for Linux
==============================

Opens SSH tunnels to Google Cloud bastion VMs through IAP, the same as

    gcloud compute ssh BASTION --zone=ZONE --tunnel-through-iap --project=PROJECT -- -N -L 3307:127.0.0.1:3306

and keeps them open (reconnects after a network drop or sleep).

Needs on this computer
  - the Google Cloud CLI (gcloud):  https://cloud.google.com/sdk/docs/install
  - the OpenSSH client (ssh), which most distributions have already

Run it straight from this folder:

    ./CloudTunnelManager

or put it in your app menu (no root needed):

    ./install.sh              installs into ~/.local
    ./install.sh --to FOLDER  keeps the program in a folder of your choice
    ./install.sh --uninstall  removes it again (add the same --to FOLDER)

Settings are kept in ~/.config/CloudTunnelManager, and the bastions' SSH host
keys in ~/.local/share/CloudTunnelManager/known_hosts.

The app uses Wayland where the desktop has it, and X11 otherwise. To stay on X11,
start it with CTM_USE_X11=1.

The notification-area icon needs a tray: GNOME shows it only with the
AppIndicator extension (Ubuntu has it on by default).
