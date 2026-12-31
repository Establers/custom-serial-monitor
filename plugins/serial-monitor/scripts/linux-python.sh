#!/bin/sh
# Run the installed interpreter, or provision a private CPython on first use.
# This same file is embedded in the Windows SSH client. Keep stdout reserved
# for the Python process (the relay uses a binary stream).
set -eu
if command -v python3 >/dev/null 2>&1; then
    exec python3 "$@"
fi

fail() { printf '%s\n' "Serial Monitor: $*" >&2; exit 127; }
[ "$(uname -s)" = Linux ] || fail 'Linux is required.'
case ${HOME:-} in /*) ;; *) fail 'An absolute HOME is required.' ;; esac
umask 077
cache="$HOME/.cache"
root="$cache/serial-monitor-runtime"
python="$root/python/bin/python3"
mkdir -p "$cache"
[ ! -L "$cache" ] && [ -d "$cache" ] || fail 'Unsafe cache directory.'
[ "$(stat -c %u "$cache")" = "$(id -u)" ] || fail 'Unexpected cache owner.'
[ $((0$(stat -c %a "$cache") & 022)) -eq 0 ] || fail 'Writable shared cache.'
if [ ! -e "$root" ] && [ ! -L "$root" ]; then
    mkdir -m 700 "$root" || [ -d "$root" ] || fail 'Cannot create the runtime directory.'
fi
[ ! -L "$root" ] && [ "$(stat -c %u:%a "$root")" = "$(id -u):700" ] || fail 'Unsafe runtime directory.'
if [ ! -e "$root/python" ] && [ ! -L "$root/python" ]; then
    # Ask the Windows relay to extend only the first-download deadline.
    if [ "$0" = serial-monitor-relay ]; then printf D; fi
    # Astral python-build-standalone. Pin the stable patch and the published
    # asset digests together. No package manager, shell profile or sudo.
    release=20261215
    version=3.15.3
    arch=$(uname -m)
    libc=gnu
    if ldd --version 2>&1 | grep -qi musl || [ -e "/lib/ld-musl-$arch.so.1" ]; then libc=musl; fi
    case "$arch-$libc" in
        x86_64-gnu) hash=8b24d2ebd7326059c68fabc9101526523421fc54b3a56e89e77b113111677da5 ;;
        x86_64-musl) hash=f0b0ada5cc7612acc12affb55c4d184cc9b412de15b9abb6945259015f281662 ;;
        aarch64-gnu) hash=f3cc37a6c2bc9e6e7b1dbae6c4b831a9c40721e06030b8421d0dc1669057e46d ;;
        aarch64-musl) hash=2ca6e2a02ce0f06589fc91051ab65773478adbb2c56965a56bf0c497cdf1fb86 ;;
        *) fail "Install python3 for $arch." ;;
    esac
    for tool in tar sha256sum mktemp; do
        command -v "$tool" >/dev/null 2>&1 || fail "Missing $tool."
    done
    url="https://github.com/astral-sh/python-build-standalone/releases/download/$release/cpython-$version%2B$release-$arch-unknown-linux-$libc-install_only_stripped.tar.gz"
    tmp=$(mktemp -d "$root/.install.XXXXXXXX")
    trap 'rm -rf -- "$tmp"' EXIT
    trap 'exit 127' HUP INT TERM
    archive="$tmp/python.tar.gz"
    if command -v curl >/dev/null 2>&1; then
        curl -q -fsSL --proto '=https' --proto-redir '=https' --connect-timeout 10 --max-time 120 -o "$archive" "$url"
    elif command -v wget >/dev/null 2>&1; then
        wget -q -T 30 -t 1 -O "$archive" "$url"
    else
        fail 'Install curl or wget, or provide python3.'
    fi
    (cd "$tmp" && printf '%s  python.tar.gz\n' "$hash" | sha256sum -c - >/dev/null) || fail 'Python archive checksum mismatch.'
    tar -xzf "$archive" -C "$tmp"
    [ "$("$tmp/python/bin/python3" -IB -c 'import socket, ssl, sys; print(sys.version.split()[0])')" = "$version" ] ||
        fail 'Python runtime check failed.'
    # Publish atomically. Concurrent installers never replace another runtime.
    mv -Tn "$tmp/python" "$root/python"
    rm -rf -- "$tmp"
    trap - EXIT HUP INT TERM
fi
[ ! -L "$root/python" ] && [ -x "$python" ] || fail 'Incomplete private Python installation.'
exec "$python" "$@"
