#!/usr/bin/env bash
# Writes Liner's MPRIS now-playing state to a JSON file the plugin reads through Wine's Z:\.
# Liner's bus name is a generic chromium.instance<PID>, so the player is picked by its Identity.
# Rewritten at least every HEARTBEAT seconds so a dead helper shows up as a stale "updated".
set -uo pipefail

IDENTITY="${LINER_IDENTITY:-@liner/client}"
INTERVAL="${LINER_POLL_INTERVAL:-2}"
HEARTBEAT=10
OUT_DIR="${XDG_STATE_HOME:-$HOME/.local/state}"
OUT="$OUT_DIR/liner-nowplaying.json"
mkdir -p "$OUT_DIR"

player=""      # playerctl name of the Liner player, e.g. chromium.instance1072936
last=""
last_write=0

find_player() {
    local name
    for name in $(busctl --user list --no-legend 2>/dev/null | awk '{print $1}' | grep '^org\.mpris\.MediaPlayer2\.'); do
        # playerctld mirrors the active player; skip it so we never latch onto the mirror.
        [[ "$name" == "org.mpris.MediaPlayer2.playerctld" ]] && continue
        if [[ "$(busctl --user get-property "$name" /org/mpris/MediaPlayer2 org.mpris.MediaPlayer2 Identity 2>/dev/null)" == "s \"$IDENTITY\"" ]]; then
            echo "${name#org.mpris.MediaPlayer2.}"
            return 0
        fi
    done
    return 1
}

write_state() {
    local status="$1" title="$2" artist="$3" album="$4" now
    now=$(date +%s)
    local key="$status"$'\x1f'"$title"$'\x1f'"$artist"$'\x1f'"$album"
    if [[ "$key" == "$last" ]] && (( now - last_write < HEARTBEAT )); then
        return
    fi
    jq -n --arg status "$status" --arg title "$title" --arg artist "$artist" --arg album "$album" \
          --argjson updated "$now" \
          '{status: $status, title: $title, artist: $artist, album: $album, updated: $updated}' \
        > "$OUT.tmp" && mv -f "$OUT.tmp" "$OUT"
    last="$key"
    last_write=$now
}

while true; do
    if [[ -z "$player" ]] || ! playerctl -p "$player" status &>/dev/null; then
        player="$(find_player || true)"
    fi

    if [[ -n "$player" ]]; then
        # Fields split on the ASCII unit separator so titles with tabs or " - " can't break it.
        status="" title="" artist="" album=""
        IFS=$'\x1f' read -r status title artist album < <(
            playerctl -p "$player" metadata --format $'{{status}}\x1f{{title}}\x1f{{artist}}\x1f{{album}}' 2>/dev/null
        ) || true
        if [[ -n "${status:-}" ]]; then
            write_state "$status" "${title:-}" "${artist:-}" "${album:-}"
        else
            write_state "Stopped" "" "" ""
        fi
    else
        write_state "Closed" "" "" ""
    fi

    sleep "$INTERVAL"
done
