#!/bin/sh
# Stands in for gcloud inside the Linux test container. It answers the calls
# the app makes, and for start-iap-tunnel it carries ssh's bytes to the
# container's own sshd (or prints IAP's 4033 refusal when /tmp/iap-mode says so).
case "$1 $2" in
    "version --format=json") echo '{"Google Cloud SDK": "999.0.0 (stand-in)"}' ;;
    "auth list") echo '[{"account":"tester@example.com","status":"ACTIVE"}]' ;;
    "config set") exit 0 ;;
    "compute ssh")
        echo "Updating project ssh metadata...done." >&2
        echo "/usr/bin/ssh -t -i $HOME/.ssh/google_compute_engine -o HostKeyAlias=compute.42 -o ProxyCommand='python3 gcloud.py compute start-iap-tunnel x %p --listen-on-stdin' root@compute.42" ;;
    "compute start-iap-tunnel")
        mode=$(cat /tmp/iap-mode 2>/dev/null || echo ok)
        if [ "$mode" = "4033" ]; then
            echo "ERROR: [0] Error during local connection to [stdin]: Error while connecting [4033: 'not authorized']." >&2
            exit 1
        fi
        echo "$*" > /tmp/iap-args
        exec socat - TCP:127.0.0.1:22 ;;
    *) echo "stand-in gcloud: not handled: $*" >&2; exit 2 ;;
esac
