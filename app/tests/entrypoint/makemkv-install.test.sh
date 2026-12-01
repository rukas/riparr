#!/bin/sh
# Tests for the MakeMKV install logic in app/docker-entrypoint.sh: picking the version, verifying the
# tarballs, keeping the previous build when a new one fails, and the status file Riparr reads.
#
# Runs anywhere with a POSIX sh, tar and sha256sum (CI's ubuntu runner, Git Bash): it sources only the
# MakeMKV install section of the entrypoint and stubs curl (served from a fake makemkv.com folder),
# make, cp and ldconfig, so nothing is downloaded or compiled.
#
#   sh app/tests/entrypoint/makemkv-install.test.sh
set -u

here="$(cd "$(dirname "$0")" && pwd)"
entrypoint="$here/../../docker-entrypoint.sh"
root="$(mktemp -d)"
trap 'rm -rf "$root"' EXIT

section="$root/install.sh"
sed -n '/^# --- MakeMKV install/,/^# A server whose drives/p' "$entrypoint" > "$section"
if ! grep -q '^install_makemkv()' "$section"; then
    echo "FAIL: couldn't find the MakeMKV install section in docker-entrypoint.sh" >&2
    exit 1
fi

site="$root/site"   # what https://www.makemkv.com/ serves
mkdir -p "$site/download/old"

# make_release <dir under site> <version>: the oss and bin tarballs of a fake MakeMKV release.
make_release() {
    src="$root/src-$2"
    mkdir -p "$src/makemkv-oss-$2" "$src/makemkv-bin-$2"
    printf '#!/bin/sh\nexit 0\n' > "$src/makemkv-oss-$2/configure"
    chmod +x "$src/makemkv-oss-$2/configure"
    echo "bin $2" > "$src/makemkv-bin-$2/README"
    (cd "$src" && tar czf "$site/$1/makemkv-oss-$2.tar.gz" "makemkv-oss-$2" \
        && tar czf "$site/$1/makemkv-bin-$2.tar.gz" "makemkv-bin-$2")
}

# publish_sums <dir under site> <version>: makemkv.com's clear-signed makemkv-sha-<version>.txt.
publish_sums() {
    {
        echo "-----BEGIN PGP SIGNED MESSAGE-----"
        echo "Hash: SHA256"
        echo ""
        (cd "$site/$1" && sha256sum "makemkv-bin-$2.tar.gz" "makemkv-oss-$2.tar.gz")
        echo "-----BEGIN PGP SIGNATURE-----"
        echo "not a real signature"
        echo "-----END PGP SIGNATURE-----"
    } > "$site/$1/makemkv-sha-$2.txt"
}

make_release download 2.0.0              # current release, pinned by the "image"
make_release download/old 1.18.1         # older, with published checksums
publish_sums download/old 1.18.1
make_release download/old 1.17.9         # older, no published checksums
make_release download/old 1.17.8         # published checksums that don't match
publish_sums download/old 1.17.8
echo "bad" >> "$site/download/old/makemkv-oss-1.17.8.tar.gz"
make_release download/old 1.17.7         # downloads, but won't compile

pinned_sums="$root/makemkv.sha256"
{
    echo "# pinned"
    (cd "$site/download" && sha256sum makemkv-oss-2.0.0.tar.gz makemkv-bin-2.0.0.tar.gz)
} > "$pinned_sums"

python="$(command -v python3 || command -v python || true)"

failures=0
fail() {
    echo "FAIL [$case_name]: $*" >&2
    failures=$((failures + 1))
}

# run_install [VAR=value ...]: install_makemkv in a subshell with the stubs; sets $status_json,
# $exit_code and $copied (the build dir that was copied into /usr).
run_install() {
    rm -f "$root/copied"
    (
        for kv in "$@"; do export "${kv?}"; done
        set -e   # as in the entrypoint
        # shellcheck disable=SC2034 # read by the sourced install section
        PUID=0 PGID=0
        MAKEMKV_CACHE="$root/cache"
        Riparr__DataPath="$root/data"
        MAKEMKV_PINNED_VERSION="${MAKEMKV_PINNED_VERSION:-2.0.0}"
        export MAKEMKV_CACHE Riparr__DataPath MAKEMKV_PINNED_VERSION
        # shellcheck source=/dev/null # the entrypoint's install section, extracted above
        . "$section"
        # shellcheck disable=SC2034 # read by the sourced install section
        MAKEMKV_CHECKSUMS="$pinned_sums"
        curl() {
            out="" url=""
            while [ $# -gt 0 ]; do
                case "$1" in
                    -o) out="$2"; shift 2 ;;
                    -*) shift ;;
                    *) url="$1"; shift ;;
                esac
            done
            file="$site/${url#https://www.makemkv.com/}"
            [ -f "$file" ] && cp_real "$file" "$out"
        }
        cp_real() { command cp "$@"; }
        # The fake 1.17.7 doesn't compile; everything else "builds" a makemkvcon into DESTDIR.
        make() {
            case "$(pwd)" in *1.17.7*) return 2 ;; esac
            for arg in "$@"; do
                case "$arg" in
                    DESTDIR=*) mkdir -p "${arg#DESTDIR=}/usr/bin" && printf "#!/bin/sh\n" > "${arg#DESTDIR=}/usr/bin/makemkvcon" \
                        && chmod +x "${arg#DESTDIR=}/usr/bin/makemkvcon" ;;
                esac
            done
        }
        nproc() { echo 1; }
        cp() { [ "$1" = "-a" ] && printf '%s' "$2" > "$root/copied"; }
        ldconfig() { :; }
        chown() { :; }
        install_makemkv
    ) > "$root/out.log" 2>&1
    exit_code=$?
    status_json="$(cat "$root/data/makemkv-install.json" 2>/dev/null || true)"
    copied="$(cat "$root/copied" 2>/dev/null || true)"
    # Riparr parses the file, so it must stay valid JSON whatever went into it (checked when Python is around).
    if [ -n "$status_json" ] && [ -n "$python" ]         && ! printf '%s' "$status_json" | "$python" -c 'import json, sys; json.load(sys.stdin)' 2>/dev/null; then
        fail "the status isn't valid JSON: $status_json"
    fi
}

expect_json() {
    case "$status_json" in
        *"$1"*) ;;
        *) fail "status should contain $1, got: $status_json" ;;
    esac
}

expect_copied() {
    [ "$copied" = "$root/cache/$1/usr/." ] || fail "expected the $1 build in use, got '$copied'"
}

expect_cached() {
    [ -f "$root/cache/$1/.complete" ] || fail "expected a cached $1 build"
}

case_name="EULA not accepted, nothing installed"
run_install
[ "$exit_code" -ne 0 ] || fail "should refuse to start"
grep -q "MAKEMKV_ACCEPT_EULA=yes" "$root/out.log" || fail "should explain the EULA"

case_name="first start installs the pinned version"
run_install MAKEMKV_ACCEPT_EULA=yes
[ "$exit_code" -eq 0 ] || fail "exit $exit_code: $(cat "$root/out.log")"
expect_json '"result":"installed"'
expect_json '"requested":"2.0.0","installed":"2.0.0","previous":""'
expect_json '"pinned":"2.0.0","verified":"pinned"'
expect_json '"message":"MakeMKV 2.0.0 installed."'
expect_cached 2.0.0
expect_copied 2.0.0

case_name="unchanged restart keeps the last change on record"
before="$status_json"
run_install MAKEMKV_ACCEPT_EULA=yes
[ "$exit_code" -eq 0 ] || fail "exit $exit_code"
[ "$status_json" = "$before" ] || fail "status was rewritten: $status_json"
expect_copied 2.0.0

case_name="an older version with published checksums replaces the build"
run_install MAKEMKV_ACCEPT_EULA=yes MAKEMKV_VERSION=1.18.1
[ "$exit_code" -eq 0 ] || fail "exit $exit_code: $(cat "$root/out.log")"
expect_json '"result":"updated"'
expect_json '"requested":"1.18.1","installed":"1.18.1","previous":"2.0.0"'
expect_json '"verified":"published"'
expect_json 'MakeMKV updated 2.0.0 → 1.18.1 on restart.'
expect_cached 1.18.1
[ ! -d "$root/cache/2.0.0" ] || fail "the old build should be dropped"
expect_copied 1.18.1

case_name="a checksum mismatch keeps the previous build"
run_install MAKEMKV_ACCEPT_EULA=yes MAKEMKV_VERSION=1.17.8
[ "$exit_code" -eq 0 ] || fail "exit $exit_code"
expect_json '"result":"failed"'
expect_json '"requested":"1.17.8","installed":"1.18.1","previous":"1.18.1"'
expect_json "doesn't match its checksum"
expect_json 'Still using MakeMKV 1.18.1.'
expect_cached 1.18.1
[ ! -d "$root/cache/1.17.8" ] || fail "nothing should be cached for 1.17.8"
expect_copied 1.18.1

case_name="a version makemkv.com doesn't have keeps the previous build"
run_install MAKEMKV_ACCEPT_EULA=yes MAKEMKV_VERSION=9.9.9
expect_json '"result":"failed"'
expect_json "couldn't download makemkv-oss-9.9.9.tar.gz"
expect_copied 1.18.1

case_name="a build failure keeps the previous build"
run_install MAKEMKV_ACCEPT_EULA=yes MAKEMKV_VERSION=1.17.7
[ "$exit_code" -eq 0 ] || fail "exit $exit_code"
expect_json '"result":"failed"'
expect_json "didn't compile"
expect_copied 1.18.1

case_name="something that isn't a version keeps the previous build"
run_install MAKEMKV_ACCEPT_EULA=yes 'MAKEMKV_VERSION=../latest"'
[ "$exit_code" -eq 0 ] || fail "exit $exit_code"
expect_json '"result":"failed"'
expect_json "isn't a MakeMKV version number"
expect_json '\"'   # the quote in the bad value is escaped, so the file stays valid JSON
expect_copied 1.18.1

case_name="going back to the installed version clears the failure"
run_install MAKEMKV_ACCEPT_EULA=yes MAKEMKV_VERSION=1.18.1
expect_json '"result":"unchanged"'
expect_json '"requested":"1.18.1","installed":"1.18.1"'
expect_copied 1.18.1

case_name="an unverifiable version installs with a warning"
run_install MAKEMKV_ACCEPT_EULA=yes MAKEMKV_VERSION=' v1.17.9 '
[ "$exit_code" -eq 0 ] || fail "exit $exit_code: $(cat "$root/out.log")"
expect_json '"result":"updated"'
expect_json '"requested":"1.17.9","installed":"1.17.9","previous":"1.18.1"'
expect_json '"verified":"none"'
expect_json "couldn't be verified"
expect_copied 1.17.9

case_name="blank MAKEMKV_VERSION goes back to the pin"
run_install MAKEMKV_ACCEPT_EULA=yes MAKEMKV_VERSION=
expect_json '"result":"updated"'
expect_json '"requested":"2.0.0","installed":"2.0.0","previous":"1.17.9"'
expect_json '"verified":"pinned"'
expect_copied 2.0.0

case_name="a failed first install stops the container"
rm -rf "$root/cache"
run_install MAKEMKV_ACCEPT_EULA=yes MAKEMKV_VERSION=9.9.9
[ "$exit_code" -ne 0 ] || fail "should stop with no MakeMKV at all"
expect_json '"result":"failed","requested":"9.9.9","installed":""'

if [ "$failures" -gt 0 ]; then
    echo "$failures check(s) failed." >&2
    exit 1
fi
echo "All MakeMKV install checks passed."
