#!/bin/sh
# Installs the Dupli agent on Linux as a systemd service. `dupli-agent install` enrolls and stages the Launcher
# but registers a service only on Windows: this script adds the systemd unit and a persistent data root.
#
#   sudo ./install-linux.sh --binary ./dupli-agent_X.Y.Z_linux_amd64 --server https://dupli.example.com --token <t>
#   sudo ./install-linux.sh --binary ./dupli-agent_X.Y.Z_linux_amd64      # enrolled machine: repair/upgrade
#
# Without --home/DUPLI_HOME the agent falls back to /tmp/Dupli on Linux (wiped at reboot): an enrollment found
# there is moved into --home, so the machine does not need a new token.
set -eu

HOME_DIR=/var/lib/dupli
SERVICE=dupli-agent
UNIT_FILE=/etc/systemd/system/$SERVICE.service
LEGACY_HOME=/tmp/Dupli
BINARY=
SERVER=
TOKEN=

usage() {
    sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'
    echo
    echo "Options: --binary <path> (required)  --server <url>  --token <t>  --home <dir> (default $HOME_DIR)"
    exit "${1:-0}"
}

die() {
    echo "error: $*" >&2
    exit 1
}

while [ $# -gt 0 ]; do
    case "$1" in
        --binary) BINARY=${2:?}; shift 2 ;;
        --server) SERVER=${2:?}; shift 2 ;;
        --token) TOKEN=${2:?}; shift 2 ;;
        --home) HOME_DIR=${2:?}; shift 2 ;;
        -h|--help) usage 0 ;;
        *) echo "unknown option: $1" >&2; usage 1 ;;
    esac
done

[ "$(id -u)" -eq 0 ] || die "run as root (sudo)"
command -v systemctl >/dev/null 2>&1 || die "systemd not found"
[ -n "$BINARY" ] || usage 1
[ -f "$BINARY" ] || die "$BINARY not found"
[ -n "$TOKEN" ] && [ -z "$SERVER" ] && die "--token requires --server"

# Stop the running Launcher first (repair/upgrade): it would restart the agent while files are being replaced.
if systemctl is-active --quiet "$SERVICE"; then
    echo "Stopping $SERVICE"
    systemctl stop "$SERVICE"
fi

if [ -z "$TOKEN" ] && [ ! -f "$HOME_DIR/config/agent.json" ] && [ -f "$LEGACY_HOME/config/agent.json" ]; then
    echo "Moving existing enrollment from $LEGACY_HOME to $HOME_DIR"
    mkdir -p "$(dirname "$HOME_DIR")"
    [ -d "$HOME_DIR" ] && rmdir "$HOME_DIR" 2>/dev/null || true
    [ -e "$HOME_DIR" ] && die "$HOME_DIR exists and is not empty: move $LEGACY_HOME there by hand"
    mv "$LEGACY_HOME" "$HOME_DIR"
fi

if [ -z "$TOKEN" ] && [ ! -f "$HOME_DIR/config/agent.json" ]; then
    die "$HOME_DIR/config/agent.json not found: the first install needs --server and --token"
fi

mkdir -p "$HOME_DIR"
chmod 700 "$HOME_DIR"
chmod +x "$BINARY"

# Enrolls (with --token) and stages versions/<ver>/ + launcher/; rewrites current.json with paths under $HOME_DIR.
if [ -n "$TOKEN" ]; then
    "$BINARY" --home "$HOME_DIR" install --server "$SERVER" --token "$TOKEN"
else
    "$BINARY" --home "$HOME_DIR" install
fi

cat > "$UNIT_FILE" <<EOF
[Unit]
Description=Dupli agent
After=network-online.target
Wants=network-online.target

[Service]
Environment=DUPLI_HOME=$HOME_DIR
ExecStart=$HOME_DIR/launcher/dupli-agent launch
Restart=always
RestartSec=10
User=root

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable "$SERVICE"
systemctl restart "$SERVICE"

echo "Installed: $SERVICE is $(systemctl is-active "$SERVICE"). Logs: journalctl -u $SERVICE -f"
