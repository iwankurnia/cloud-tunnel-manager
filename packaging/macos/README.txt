Cloud Tunnel Manager for macOS
==============================

Drag "Cloud Tunnel Manager.app" to Applications.

The app is not signed by Apple. The first time, right-click it and choose
Open, then Open again. If macOS still refuses, run once in Terminal:

    xattr -dr com.apple.quarantine "/Applications/Cloud Tunnel Manager.app"

Needs the Google Cloud CLI (gcloud). The app looks in Homebrew's folders
(/opt/homebrew, /usr/local) and ~/google-cloud-sdk; if yours is elsewhere,
choose it under Advanced options. macOS ships the ssh client.

Settings are kept in ~/Library/Application Support/CloudTunnelManager.
