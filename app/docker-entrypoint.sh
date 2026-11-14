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

# Riparr's own data (settings and releases databases, covers, evidence, Whisper models) lives in
# /config/data so it survives container recreation. Recursive, so a changed PUID/PGID can still
# write what an earlier run created. /config/makemkv (the compiled MakeMKV) stays root-owned.
mkdir -p /config/data
chown -R "$PUID:$PGID" /config/data 2>/dev/null || true

# makemkvcon reads/writes ~/.MakeMKV/settings.conf (Riparr sets the per-rip track selection rule
# there). The runtime user's home is /app (image-owned), so pre-create the dir and hand it over.
mkdir -p /app/.MakeMKV
chown "$PUID:$PGID" /app/.MakeMKV 2>/dev/null || true

# --- MakeMKV install (compiled on first start) ---------------------------------
# The image ships no MakeMKV: makemkv-bin is proprietary and its EULA doesn't allow redistribution.
# Instead each container downloads MAKEMKV_VERSION from makemkv.com and compiles it once, after the
# user accepts the EULA with MAKEMKV_ACCEPT_EULA=yes. The build is staged under /usr and cached in
# /config/makemkv/<version>; every start copies it into place (a few MB), so only the first start of
# a new version pays the few-minute compile. If that build fails (offline, or makemkv.com is
# unreachable) an older cached build is used instead, with a warning.
MAKEMKV_CACHE=/config/makemkv

# sha256sum-format checksums of the tarballs for the version(s) this image knows about. A tarball
# listed here must match; one that isn't (a MAKEMKV_VERSION override) is used with a warning.
MAKEMKV_CHECKSUMS=/usr/local/share/riparr/makemkv.sha256

# makemkv.com serves the current release from /download/ and moves older ones to /download/old/,
# so a pinned version keeps downloading after MakeMKV ships a newer one.
download_makemkv_tarball() {
    name="$1"
    out="$2"
    for dir in download download/old; do
        if curl -fsL -o "$out" "https://www.makemkv.com/${dir}/${name}"; then
            verify_makemkv_tarball "$name" "$out"
            return
        fi
    done
    echo "ERROR: could not download ${name} from makemkv.com (tried /download/ and /download/old/)." >&2
    return 1
}

verify_makemkv_tarball() {
    name="$1"
    file="$2"
    expected="$(awk -v n="$name" '$2 == n || $2 == "*" n { print $1 }' "$MAKEMKV_CHECKSUMS" 2>/dev/null | head -n1)"
    if [ -z "$expected" ]; then
        echo "WARNING: no known checksum for ${name}; it can't be verified." >&2
        return 0
    fi
    actual="$(sha256sum "$file" | cut -d' ' -f1)"
    if [ "$actual" != "$expected" ]; then
        echo "ERROR: ${name} doesn't match its known checksum (expected ${expected}, got ${actual})." >&2
        return 1
    fi
}

build_makemkv() {
    ver="$1"
    dest="$2"
    work="$(mktemp -d)"
    stage="$work/stage"
    log="$work/build.log"

    echo "Downloading and compiling MakeMKV ${ver} (first start of this version only; takes a few minutes)…"
    for pkg in oss bin; do
        tarball="$work/makemkv-${pkg}-${ver}.tar.gz"
        if ! download_makemkv_tarball "makemkv-${pkg}-${ver}.tar.gz" "$tarball" \
            || ! tar xzf "$tarball" -C "$work"; then
            rm -rf "$work"
            return 1
        fi
    done

    # Headless: makemkvcon only, no Qt GUI. The bin package is prebuilt; `make install` just stages it,
    # and tmp/eula_accepted records the acceptance the user gave through MAKEMKV_ACCEPT_EULA.
    if ! { cd "$work/makemkv-oss-${ver}" \
            && ./configure --disable-gui --prefix=/usr \
            && make -j"$(nproc)" \
            && make install DESTDIR="$stage" \
            && cd "$work/makemkv-bin-${ver}" \
            && mkdir -p tmp && echo "accepted" > tmp/eula_accepted \
            && make install DESTDIR="$stage"; } >"$log" 2>&1 \
        || [ ! -x "$stage/usr/bin/makemkvcon" ]; then
        echo "ERROR: MakeMKV ${ver} failed to build. Last lines of the build log:" >&2
        tail -n 20 "$log" >&2
        cd /
        rm -rf "$work"
        return 1
    fi
    cd /

    mkdir -p "$MAKEMKV_CACHE"
    rm -rf "$dest"
    mv "$stage" "$dest"
    touch "$dest/.complete"
    rm -rf "$work"
    # Only the current build is kept; older versions are dropped once this one succeeds.
    for old in "$MAKEMKV_CACHE"/*; do
        [ "$old" = "$dest" ] || rm -rf "$old"
    done
    echo "MakeMKV ${ver} compiled and cached in ${dest}."
}

install_makemkv() {
    ver="${MAKEMKV_VERSION:?MAKEMKV_VERSION is not set}"
    cached="$MAKEMKV_CACHE/$ver"

    if [ ! -f "$cached/.complete" ]; then
        case "$(printf '%s' "${MAKEMKV_ACCEPT_EULA:-}" | tr '[:upper:]' '[:lower:]')" in
            yes|y|true|1) ;;
            *)
                cat >&2 <<'EOF'
ERROR: MakeMKV is not installed yet.

Riparr does not bundle MakeMKV. On first start it downloads MakeMKV from makemkv.com and compiles
it inside this container, which requires accepting the MakeMKV EULA:
    https://www.makemkv.com/eula/

Set MAKEMKV_ACCEPT_EULA=yes to confirm you accept it, and map /config to a persistent folder so
the build is kept between container updates.
EOF
                exit 1
                ;;
        esac

        if ! build_makemkv "$ver" "$cached"; then
            fallback="$(ls -d "$MAKEMKV_CACHE"/*/.complete 2>/dev/null | sort -V | tail -n1)"
            if [ -z "$fallback" ]; then
                echo "ERROR: no MakeMKV build is available; Riparr cannot rip without it." >&2
                exit 1
            fi
            cached="$(dirname "$fallback")"
            echo "WARNING: using the cached MakeMKV $(basename "$cached") build instead of ${ver}." >&2
        fi
    fi

    cp -a "$cached/usr/." /usr/
    ldconfig
}
# A server whose drives are all on Riparr Agents (Riparr__Drives__Local=false) never runs MakeMKV itself:
# each agent PC has its own MakeMKV and key. Skip the download, the build and the EULA then.
case "$(printf '%s' "${Riparr__Drives__Local:-true}" | tr '[:upper:]' '[:lower:]')" in
    false|0|no)
        LOCAL_DRIVES=no
        echo "Riparr__Drives__Local=false: the drives are on Riparr Agents, so MakeMKV isn't set up in this container."
        ;;
    *) LOCAL_DRIVES=yes ;;
esac
if [ "$LOCAL_DRIVES" = yes ]; then install_makemkv; fi

# --- MakeMKV registration key -------------------------------------------------
# Mirrors jlesage/makemkv: MAKEMKV_KEY seeds makemkvcon's registration key (app_Key) in
# settings.conf. Opt-in: "BETA" fetches the current public beta key from the MakeMKV forum, and
# any other non-empty value is written verbatim (a user's own beta/purchased key). Empty (the
# default) leaves the file untouched, so a key set previously survives; with no key at all MakeMKV
# runs in its trial mode. Riparr only ever rewrites app_DefaultSelectionString, so app_Key persists
# across rips.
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
if [ "$LOCAL_DRIVES" = yes ]; then configure_makemkv_key; fi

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
