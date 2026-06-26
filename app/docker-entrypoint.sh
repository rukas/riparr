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

# Output volume owned by the runtime user so rips land with the right ownership on the share.
mkdir -p /output
chown "$PUID:$PGID" /output 2>/dev/null || true

# Give the runtime user read/write on any passed-through optical device(s).
for dev in /dev/sr*; do
    [ -e "$dev" ] || continue
    chgrp "$PGID" "$dev" 2>/dev/null || true
    chmod g+rw "$dev" 2>/dev/null || true
done

echo "Starting Riparr as UID:GID ${PUID}:${PGID} (umask ${UMASK})"
exec gosu "${PUID}:${PGID}" dotnet Riparr.Web.dll
