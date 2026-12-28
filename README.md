# Cloud Tunnel Manager

A small portable app for Windows, Linux and macOS that opens SSH tunnels to
Google Cloud bastion VMs through IAP and keeps them open. Each tunnel is the
same as typing

```
gcloud compute ssh BASTION --zone=ZONE --tunnel-through-iap --project=PROJECT -- -N -L 3307:127.0.0.1:3306
```

but with a window: several tunnels side by side, Google sign-in, automatic
reconnects, and plain-English reasons when something is refused.

![Connected](docs/connected.png)

## What it does

- **Google account**: shows the accounts gcloud is signed in with, switches the
  active one (`gcloud config set account`), signs in (`gcloud auth login`, opens
  the browser, with a link if no browser opens) and signs out (`gcloud auth revoke`).
  When Google asks for the sign-in again (a Workspace reauthentication, which
  gcloud cannot prompt for from the app), the tunnel stops, the button becomes
  **Sign in again…** (`gcloud auth login <account>`), and the tunnels that
  stopped for it reconnect once you have signed in.
- **Tunnels**: a list of saved tunnels, each with its own Connect/Disconnect
  button. Several can be open at once (staging on 3307, production on 3308).
  Each one is: local port → bastion VM over IAP → host:port as seen from the bastion.
- **Keeps it open**: reconnects after a dropped link, a network change or the
  computer waking from sleep, until you press Disconnect.
- **Security codes**: when a bastion has two-step verification on
  (`enable-oslogin-2fa`), the app notices that it wants a security code after the
  SSH key, and asks for it in a window: which method, the code (with a link to
  the page that gives it, such as g.co/sc), or a phone prompt to approve. The
  code goes straight to ssh and is never saved or logged. Every new connection
  needs a new code, so after a drop the app asks once more; with no answer within
  two minutes, or a wrong code, the tunnel stops instead of retrying. Several
  tunnels that need a code (Connect all) ask one by one; the others open meanwhile.
- **Says why**: failures a retry cannot fix stop the tunnel with the reason and
  the fix, for example IAP 4033 (needs `roles/iap.tunnelResourceAccessor`), a
  refused SSH key (needs `roles/compute.osLogin`), a missing VM, a taken local
  port or an expired sign-in.
- **Copy gcloud command** puts the equivalent terminal one-liner on the
  clipboard, with the `--` quoted on Windows (PowerShell otherwise drops it).
- **Connect all** opens every saved tunnel that is not open yet (header and
  notification-area menu); the window stays where it is once a tunnel opens.
- Notification-area icon. Minimise goes to the taskbar; the close button keeps
  the app running in the notification area (optional, on by default) and
  **Exit** in its menu quits. One copy per user: opening the app again from
  the Start menu or a shortcut brings the running copy forward. The tunnels
  close with the app. When the app is killed outright, Windows ends the tunnels at
  once (job object); on Linux and macOS the next start closes any tunnel left
  behind, recognised by the app's own known_hosts file on ssh's command line.
- Alerts at start-up when gcloud or ssh is missing, with the way to get it.
- **Wayland and X11 on Linux**: native Wayland windows where the desktop has
  Wayland, X11 otherwise, chosen by itself at start-up. Set `CTM_USE_X11=1` to stay
  on X11 (through XWayland).

![Security code](docs/security-code.png)

![IAP refused](docs/iap-refused.png)

## How it works

`gcloud compute ssh` on Windows always runs PuTTY in its own window. Instead
the app runs the system's OpenSSH client on every platform:

1. `gcloud compute ssh BASTION --tunnel-through-iap --dry-run --quiet` once per
   Connect. This lets gcloud make and register the SSH key (OS Login or
   metadata) and gives the user name and the `compute.<id>` host alias.
2. `ssh -N -T -L 127.0.0.1:LOCAL:HOST:PORT -o ProxyCommand="gcloud compute
   start-iap-tunnel BASTION %p --listen-on-stdin …" user@compute.<id>` with
   keep-alives, `ExitOnForwardFailure`, and its own known_hosts file. ssh asks for
   a security code through `SSH_ASKPASS` (OpenSSH 8.4 or newer): it starts the app
   again as a windowless helper, which passes the question to the running app over
   a named pipe.
3. The tunnel counts as open once the local port is listening. Drops are seen
   from ssh exiting (its keep-alives notice a dead link within a minute) and
   from `tunnel.cloudproxy.app:443` becoming unreachable. Nothing is ever sent
   through the tunnel to test it.

### Wayland

Avalonia's own Wayland backend (`Avalonia.Wayland`, 12.1 and later) draws the
windows; `Program.cs` asks for it first and falls back to X11. Wayland lets no app
raise its own window, keep it on top or learn that it is minimised, so there:

- opening the app again, or **Open** in the notification-area menu, closes and
  reopens a window that is not the active one, which brings it to the front. A
  window with a question on screen is left where it is;
- the security code window opens on its own, not attached to the main window,
  whenever the main window is not the active one;
- the icon and name come from the installed `cloud-tunnel-manager.desktop`, so run
  `install.sh` to see them in the taskbar.

## Needs on the computer

- The Google Cloud CLI (`gcloud`): https://cloud.google.com/sdk/docs/install
- An OpenSSH client: built into Windows 10/11 and macOS, standard on Linux.

The app looks for both in the usual places; Advanced options can point at
other copies.

## Build

Needs the .NET 10 SDK and PowerShell 7. On Windows:

```
.\build.ps1               # all five targets into dist\
.\build.ps1 -Test         # also the tests (fakessh stands in for ssh)
.\build.ps1 -Test -Live   # plus one real gcloud + ssh run (see below)
```

`-Live` connects to the bastion named in the environment variables
`CTM_LIVE_PROJECT`, `CTM_LIVE_ZONE` and `CTM_LIVE_INSTANCE`.

Linux, in a container (Docker Desktop; the first run builds a ~550 MB image):

```
.\build.ps1 -Targets linux-x64
.\tests\linux\run.ps1 -OutDir $env:TEMP\ctm-linux
```

The container has a virtual display, a real OpenSSH server, a fake database
on port 3306 and a stand-in gcloud in a folder whose name has a space. The
script runs the test suite on Linux, then drives the real window: real ssh,
real ProxyCommand and `-L` forward, data read through the tunnel, a second
tunnel, server-side drops and reconnects, IAP 4033, SIGTERM and `kill -9`
(the next start closes a tunnel left behind), and the missing-programs alert.
Screenshots and logs land in `-OutDir`.

| File | What |
| --- | --- |
| `CloudTunnelManager-win-x64.exe` | single file, settings saved beside it |
| `CloudTunnelManager-linux-x64.tar.gz`, `-linux-arm64` | binary, `.desktop`, icon, `install.sh` |
| `CloudTunnelManager-osx-arm64.tar.gz`, `-osx-x64` | `Cloud Tunnel Manager.app` (unsigned) |

Settings: beside the `.exe` on Windows (falls back to `%APPDATA%`),
`~/.config/CloudTunnelManager` on Linux, `~/Library/Application Support/CloudTunnelManager`
on macOS. Host keys: `known_hosts` in the per-user data folder.

The first run starts with two example tunnels, staging and production; they are
defined in `src/Core/Settings.cs` (`KnownTunnels`) and can be edited or deleted
in the app.

## Layout

- `src/Core`: no UI. `GcloudCli` (accounts, sign-in, dry-run), `SshTunnel`
  (ssh arguments, error wording), `AskPass` and
  `CodeQueue` (security codes, one at a time), `TunnelController` (one tunnel's
  life cycle), `Settings`, `ToolLocator`, `PortInspector`, `ChildProcessJob`.
- `src/App`: the Avalonia window.
- `tests`: console test runner plus `FakeSsh`, a stand-in ssh that listens,
  drops or prints IAP/ssh errors on request.
- `tools`: icon drawing (`IconFactory.cs`) and `make-icons.ps1`.
