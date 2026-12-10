#!/bin/sh
set -eu

root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
if [ "$#" -ne 1 ]; then
    echo "Usage: $0 path/to/linux-amd64.deb" >&2
    exit 2
fi
input=$1
name=$(dpkg-deb -f "$input" Package)
version=$(dpkg-deb -f "$input" Version)
arch=$(dpkg-deb -f "$input" Architecture)
if [ "$name" != minecraft-account-manager ] || [ "$arch" != amd64 ]; then
    echo "Expected an amd64 Minecraft Account Manager package." >&2
    exit 2
fi
case "$version" in
    ''|*[!0-9.]*) echo "Invalid version: $version" >&2; exit 2 ;;
esac

stage=$(mktemp -d)
trap 'rm -r -- "$stage"' EXIT
dpkg-deb -x "$input" "$stage"
test -x "$stage/opt/$name/MinecraftAccountManager"
test -f "$stage/usr/share/applications/$name.desktop"
size=$(du -sb "$stage/opt" "$stage/usr" | awk '{sum += $1} END {print sum}')
cat > "$stage/.PKGINFO" <<EOF
pkgname = $name
pkgbase = $name
pkgver = $version-1
pkgdesc = Desktop manager for Minecraft accounts, cookies and proxies
url = https://github.com/GauCandy/Minecraft_Acccout_Manager
builddate = $(date +%s)
packager = Minecraft Account Manager
size = $size
arch = x86_64
license = AGPL-3.0-only
EOF
for dep in glibc gcc-libs icu openssl fontconfig freetype2 libx11 libxcb libxext libice libsm libxrandr libxi libxcursor libxrender zlib xdg-utils; do
    printf 'depend = %s\n' "$dep" >> "$stage/.PKGINFO"
done
printf '%s\n' 'optdepend = jdk-openjdk: Java development tools for the Game feature' >> "$stage/.PKGINFO"

output="$root/publish/$name-$version-1-x86_64.pkg.tar.zst"
tar --format=posix --numeric-owner --owner=0 --group=0 --zstd -cf "$output" -C "$stage" .PKGINFO opt usr
printf '%s\n' "$output"
