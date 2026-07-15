#!/bin/sh
# Entrypoint: apply Unraid-standard PUID/PGID/UMASK, grant the runtime user access to the
# passed-through optical drive and the output volume, then drop privileges and start the app.
set -e

PUID="${PUID:-99}"
PGID="${PGID:-100}"
UMASK="${UMASK:-022}"
umask "$UMASK"

# Create a group/user matching the requested ids (-o allows reusing existing ids, e.g. 99/100).
if ! getent group riparr >/dev/null 2>&1; then
    groupadd -o -g "$PGID" riparr
fi
if ! getent passwd riparr >/dev/null 2>&1; then
    useradd -o -u "$PUID" -g "$PGID" -M -d /app -s /usr/sbin/nologin riparr
fi

# Output volumes owned by the runtime user so rips land with the right ownership on the shares.
# The movie/TV library roots are the folders Plex watches; /identify is the rip-to-identify staging.
for vol in /movies /tv /identify; do
    mkdir -p "$vol"
    chown "$PUID:$PGID" "$vol" 2>/dev/null || true
done

# makemkvcon reads/writes ~/.MakeMKV/settings.conf (Riparr sets the per-rip track selection rule
# there). The runtime user's home is /app (image-owned), so pre-create the dir and hand it over.
mkdir -p /app/.MakeMKV
chown "$PUID:$PGID" /app/.MakeMKV 2>/dev/null || true

# --- MakeMKV registration key -------------------------------------------------
# Mirrors jlesage/makemkv: MAKEMKV_KEY seeds makemkvcon's registration key (app_Key) in
# settings.conf. "BETA" (the default) fetches the current public beta key from the MakeMKV forum;
# any other non-empty value is written verbatim (a user's own beta/purchased key). Empty leaves the
# file untouched, so a key set previously — or through the GUI — survives. Riparr only ever rewrites
# app_DefaultSelectionString, so app_Key persists across rips.
SETTINGS_CONF=/app/.MakeMKV/settings.conf
configure_makemkv_key() {
    key="${MAKEMKV_KEY:-}"
    [ -z "$key" ] && return 0

    if [ "$key" = "BETA" ]; then
        echo "Fetching current MakeMKV public beta key…"
        key="$(curl -fsSL "https://forum.makemkv.com/forum/viewtopic.php?t=1053" 2>/dev/null \
            | grep -oE 'T-[A-Za-z0-9@_]{60,}' | head -n1 || true)"
        if [ -z "$key" ]; then
            echo "WARNING: could not fetch the MakeMKV beta key (offline?); leaving registration as-is." >&2
            return 0
        fi
    fi

    # Rewrite app_Key while preserving every other line byte-for-byte (grep -v drops the old key line;
    # the value is quoted verbatim so keys with special chars are safe — no shell/sed interpolation).
    tmp="$(mktemp)"
    [ -f "$SETTINGS_CONF" ] && grep -v '^app_Key' "$SETTINGS_CONF" > "$tmp" || true
    printf 'app_Key = "%s"\n' "$key" >> "$tmp"
    mv "$tmp" "$SETTINGS_CONF"
    chown "$PUID:$PGID" "$SETTINGS_CONF" 2>/dev/null || true
}
configure_makemkv_key

# Give the runtime user read/write on any passed-through optical device(s).
for dev in /dev/sr*; do
    [ -e "$dev" ] || continue
    chgrp "$PGID" "$dev" 2>/dev/null || true
    chmod g+rw "$dev" 2>/dev/null || true
done

echo "Starting Riparr as UID:GID ${PUID}:${PGID} (umask ${UMASK})"
# Explicit HOME so both the app and the makemkvcon child resolve ~/.MakeMKV to the same place.
export HOME=/app
exec gosu "${PUID}:${PGID}" dotnet Riparr.Web.dll
