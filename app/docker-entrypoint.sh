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
