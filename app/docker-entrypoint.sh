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
# Instead each container downloads MakeMKV from makemkv.com and compiles it once, after the user
# accepts the EULA with MAKEMKV_ACCEPT_EULA=yes. The build is staged under /usr and cached in
# /config/makemkv/<version>; every start copies it into place (a few MB), so only the first start of
# a new version pays the few-minute compile.
#
# The version is MAKEMKV_VERSION when it's set (the Unraid template's "MakeMKV Version"), otherwise the
# one this image pins (MAKEMKV_PINNED_VERSION, from the Dockerfile). Changing it and restarting installs
# that version. If it can't be downloaded, verified or built (offline, a typo, makemkv.com unreachable),
# the build already in the cache keeps running and the failure is reported.
MAKEMKV_CACHE="${MAKEMKV_CACHE:-/config/makemkv}"

# sha256sum-format checksums of the tarballs for the version this image pins. Another version is checked
# against the makemkv-sha-<version>.txt makemkv.com publishes next to its tarballs; one with neither is
# installed, but the status says it couldn't be verified.
MAKEMKV_CHECKSUMS="${MAKEMKV_CHECKSUMS:-/usr/local/share/riparr/makemkv.sha256}"

# What this start did about MakeMKV, as one line of JSON that Riparr shows in Settings → MakeMKV, on the
# Health page and in the status API. Rewritten when something changes; an unchanged start leaves the last
# change on record (so "updated on restart" survives another restart) unless the requested version moved.
MAKEMKV_STATUS="${Riparr__DataPath:-/config/data}/makemkv-install.json"

# How the tarballs of the build in progress were checked: pinned, published or none (the weakest of the
# two tarballs). And why the last build failed, as a sentence for the status.
MAKEMKV_VERIFIED=
MAKEMKV_FAILURE=

# makemkv.com serves the current release from /download/ and moves older ones to /download/old/,
# so a pinned version keeps downloading after MakeMKV ships a newer one.
fetch_makemkv() {
    name="$1"
    out="$2"
    for dir in download download/old; do
        if curl -fsL -o "$out" "https://www.makemkv.com/${dir}/${name}"; then
            return 0
        fi
    done
    return 1
}

# The sha256 a sha256sum-format file lists for a file name (plain or "*name"), or nothing. makemkv.com's
# sha files are PGP clear-signed, which leaves the "<hash>  <name>" lines as they are.
checksum_for() {
    awk -v n="$1" '$2 == n || $2 == "*" n { print $1 }' "$2" 2>/dev/null | grep -E '^[0-9a-f]{64}$' | head -n1
}

download_makemkv_tarball() {
    name="$1"
    out="$2"
    published="$3"
    if ! fetch_makemkv "$name" "$out"; then
        echo "ERROR: could not download ${name} from makemkv.com (tried /download/ and /download/old/)." >&2
        MAKEMKV_FAILURE="couldn't download ${name} from makemkv.com."
        return 1
    fi
    verify_makemkv_tarball "$name" "$out" "$published"
}

verify_makemkv_tarball() {
    name="$1"
    file="$2"
    published="$3"
    how=pinned
    expected="$(checksum_for "$name" "$MAKEMKV_CHECKSUMS")"
    if [ -z "$expected" ] && [ -n "$published" ]; then
        how=published
        expected="$(checksum_for "$name" "$published")"
    fi
    if [ -z "$expected" ]; then
        echo "WARNING: no checksum for ${name} in this image or on makemkv.com; it can't be verified." >&2
        MAKEMKV_VERIFIED=none
        return 0
    fi
    actual="$(sha256sum "$file" | cut -d' ' -f1)"
    if [ "$actual" != "$expected" ]; then
        echo "ERROR: ${name} doesn't match its ${how} checksum (expected ${expected}, got ${actual})." >&2
        MAKEMKV_FAILURE="${name} doesn't match its checksum, so it wasn't installed."
        return 1
    fi
    case "$MAKEMKV_VERIFIED" in
        ""|pinned) MAKEMKV_VERIFIED="$how" ;;
    esac
}

build_makemkv() {
    ver="$1"
    dest="$2"
    work="$(mktemp -d)"
    stage="$work/stage"
    log="$work/build.log"
    MAKEMKV_VERIFIED=
    MAKEMKV_FAILURE=

    echo "Downloading and compiling MakeMKV ${ver} (first start of this version only; takes a few minutes)…"
    # A version this image doesn't pin is checked against the checksums makemkv.com publishes for it.
    published=""
    if [ -z "$(checksum_for "makemkv-oss-${ver}.tar.gz" "$MAKEMKV_CHECKSUMS")" ]; then
        published="$work/makemkv-sha-${ver}.txt"
        if ! fetch_makemkv "makemkv-sha-${ver}.txt" "$published"; then
            published=""
        fi
    fi
    for pkg in oss bin; do
        tarball="$work/makemkv-${pkg}-${ver}.tar.gz"
        if ! download_makemkv_tarball "makemkv-${pkg}-${ver}.tar.gz" "$tarball" "$published"; then
            rm -rf "$work"
            return 1
        fi
        if ! tar xzf "$tarball" -C "$work"; then
            MAKEMKV_FAILURE="makemkv-${pkg}-${ver}.tar.gz isn't a valid archive."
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
        MAKEMKV_FAILURE="it didn't compile (the container log has the build output)."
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

# The newest complete build in the cache (normally the only one), or nothing.
cached_makemkv_version() {
    newest="$(ls -d "$MAKEMKV_CACHE"/*/.complete 2>/dev/null | sort -V | tail -n1)"
    if [ -n "$newest" ]; then
        basename "$(dirname "$newest")"
    fi
}

json_str() {
    printf '%s' "$1" | tr -d '\r\n' | sed 's/\\/\\\\/g; s/"/\\"/g'
}

# write_makemkv_status <result> <requested> <installed> <previous> <verified> <message>
# result: installed (first install), updated, unchanged or failed. verified: pinned, published, none or "".
write_makemkv_status() {
    mkdir -p "$(dirname "$MAKEMKV_STATUS")"
    tmp="${MAKEMKV_STATUS}.tmp"
    printf '{"result":"%s","requested":"%s","installed":"%s","previous":"%s","pinned":"%s","verified":"%s","message":"%s","at":"%s"}\n' \
        "$(json_str "$1")" "$(json_str "$2")" "$(json_str "$3")" "$(json_str "$4")" \
        "$(json_str "${MAKEMKV_PINNED_VERSION:-}")" "$(json_str "$5")" "$(json_str "$6")" \
        "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$tmp" && mv "$tmp" "$MAKEMKV_STATUS"
    chown "$PUID:$PGID" "$MAKEMKV_STATUS" 2>/dev/null || true
}

install_makemkv() {
    # Trimmed, and a leading "v" dropped ("v1.18.1" is how makemkv.com writes it).
    ver="$(printf '%s' "${MAKEMKV_VERSION:-${MAKEMKV_PINNED_VERSION:-}}" | tr -d '[:space:]')"
    ver="${ver#[vV]}"
    previous="$(cached_makemkv_version)"

    # The version names a folder and a download URL, so only a plain version number gets that far.
    if ! printf '%s' "$ver" | grep -Eq '^[0-9]+(\.[0-9]+){1,3}$'; then
        echo "ERROR: MAKEMKV_VERSION=\"${ver}\" isn't a MakeMKV version number (like 1.18.1)." >&2
        if [ -z "$previous" ]; then
            write_makemkv_status failed "$ver" "" "" "" \
                "MAKEMKV_VERSION \"${ver}\" isn't a MakeMKV version number (like 1.18.1), and no MakeMKV is installed."
            exit 1
        fi
        write_makemkv_status failed "$ver" "$previous" "$previous" "" \
            "MAKEMKV_VERSION \"${ver}\" isn't a MakeMKV version number (like 1.18.1). Still using MakeMKV ${previous}."
        cached="$MAKEMKV_CACHE/$previous"
    elif [ -f "$MAKEMKV_CACHE/$ver/.complete" ]; then
        cached="$MAKEMKV_CACHE/$ver"
        if ! grep -qF "\"requested\":\"${ver}\"" "$MAKEMKV_STATUS" 2>/dev/null; then
            write_makemkv_status unchanged "$ver" "$ver" "" "" "MakeMKV ${ver} is installed."
        fi
    else
        cached="$MAKEMKV_CACHE/$ver"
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

        if build_makemkv "$ver" "$cached"; then
            if [ -z "$previous" ]; then
                result=installed
                message="MakeMKV ${ver} installed."
            else
                result=updated
                message="MakeMKV updated ${previous} → ${ver} on restart."
            fi
            if [ "$MAKEMKV_VERIFIED" = none ]; then
                message="${message} Its download couldn't be verified: neither this image nor makemkv.com has a checksum for it."
            fi
            write_makemkv_status "$result" "$ver" "$ver" "$previous" "$MAKEMKV_VERIFIED" "$message"
        else
            if [ -z "$previous" ]; then
                write_makemkv_status failed "$ver" "" "" "" "Couldn't install MakeMKV ${ver}: ${MAKEMKV_FAILURE}"
                echo "ERROR: no MakeMKV build is available; Riparr cannot rip without it." >&2
                exit 1
            fi
            write_makemkv_status failed "$ver" "$previous" "$previous" "" \
                "Couldn't install MakeMKV ${ver}: ${MAKEMKV_FAILURE} Still using MakeMKV ${previous}."
            echo "WARNING: using the cached MakeMKV ${previous} build instead of ${ver}." >&2
            cached="$MAKEMKV_CACHE/$previous"
        fi
    fi

    cp -a "$cached/usr/." /usr/
    ldconfig
}
# A server whose drives are all on Riparr Agents (USE_LOCAL_DRIVES=false) never runs MakeMKV itself:
# each agent PC has its own MakeMKV and key. Skip the download, the build and the EULA then.
# The long name Riparr__Drives__Local wins over USE_LOCAL_DRIVES, as it does in the app; blank means unset.
case "$(printf '%s' "${Riparr__Drives__Local:-${USE_LOCAL_DRIVES:-true}}" | tr '[:upper:]' '[:lower:]')" in
    false|0|no)
        LOCAL_DRIVES=no
        echo "USE_LOCAL_DRIVES=false: the drives are on Riparr Agents, so MakeMKV isn't set up in this container."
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
    # the value is quoted verbatim so keys with special chars are safe - no shell/sed interpolation).
    tmp="$(mktemp)"
    [ -f "$SETTINGS_CONF" ] && grep -v '^app_Key' "$SETTINGS_CONF" > "$tmp" || true
    printf 'app_Key = "%s"\n' "$key" >> "$tmp"
    mv "$tmp" "$SETTINGS_CONF"
    chown "$PUID:$PGID" "$SETTINGS_CONF" 2>/dev/null || true
}
if [ "$LOCAL_DRIVES" = yes ]; then configure_makemkv_key; fi

# Give the runtime user read/write on any passed-through optical device(s): the block node (/dev/sr*)
# and its SCSI generic node (/dev/sg*), which makemkvcon reads the disc through. Without the sg node it
# finds no titles. Only the nodes passed into the container are here, and an sg node the kernel says is
# some other kind of device (SCSI type 5 is CD/DVD; a disk is 0) is left alone, so passing the wrong
# sg node by mistake doesn't hand the runtime user raw access to a hard drive.
for dev in /dev/sr* /dev/sg*; do
    [ -e "$dev" ] || continue
    case "$dev" in
        /dev/sg*)
            # Looked up by minor number (sgN is minor N), not name, in case it was passed in renamed.
            minor="$(stat -c %T "$dev" 2>/dev/null || true)"
            type=""
            if [ -n "$minor" ]; then
                type="$(cat "/sys/class/scsi_generic/sg$((0x$minor))/device/type" 2>/dev/null || true)"
            fi
            if [ -n "$type" ] && [ "$type" != 5 ]; then
                echo "WARNING: ${dev} isn't an optical drive (SCSI type ${type}); not granting access to it." >&2
                continue
            fi
            ;;
    esac
    chgrp "$PGID" "$dev" 2>/dev/null || true
    chmod g+rw "$dev" 2>/dev/null || true
done

echo "Starting Riparr as UID:GID ${PUID}:${PGID} (umask ${UMASK})"
# Explicit HOME so both the app and the makemkvcon child resolve ~/.MakeMKV to the same place.
export HOME=/app
exec gosu "${PUID}:${PGID}" dotnet Riparr.Web.dll
