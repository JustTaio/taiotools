#!/usr/bin/env bash
# Installs the Liner now-playing helper for LinerHonorific as a systemd user service.
set -euo pipefail
cd "$(dirname "$0")"

for cmd in playerctl jq busctl; do
    command -v "$cmd" >/dev/null || { echo "Missing '$cmd'. Install it first (e.g. sudo pacman -S playerctl jq)." >&2; exit 1; }
done

install -Dm755 liner-helper/liner-nowplaying.sh "$HOME/.local/bin/liner-nowplaying.sh"
install -Dm644 liner-helper/liner-nowplaying.service "$HOME/.config/systemd/user/liner-nowplaying.service"

systemctl --user daemon-reload
systemctl --user enable --now liner-nowplaying.service
systemctl --user restart liner-nowplaying.service

echo "Helper running. It writes ${XDG_STATE_HOME:-$HOME/.local/state}/liner-nowplaying.json"
echo "Check it with: systemctl --user status liner-nowplaying"
