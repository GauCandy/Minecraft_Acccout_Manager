#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
version=1.1.0
stage=$(mktemp -d /tmp/minecraft-account-manager-deb.XXXXXX)
trap 'rm -rf -- "$stage"' EXIT HUP INT TERM
mkdir -p "$stage/DEBIAN" "$stage/opt/minecraft-account-manager" \
    "$stage/usr/share/applications" "$stage/usr/share/icons/hicolor/256x256/apps" \
    "$stage/usr/share/doc/minecraft-account-manager"
cp "$root/publish/linux-x64/MinecraftAccountManager" "$stage/opt/minecraft-account-manager/"
cp "$root/agent/mc-session-agent.jar" "$stage/opt/minecraft-account-manager/"
cp "$root/LICENSE" "$root/DIEU-KHOAN-SU-DUNG.md" "$root/src/Assets/NotoEmoji-OFL.txt" "$stage/opt/minecraft-account-manager/"
cp "$root/packaging/linux.desktop" "$stage/usr/share/applications/minecraft-account-manager.desktop"
cp "$root/src/Assets/cookie.png" "$stage/usr/share/icons/hicolor/256x256/apps/minecraft-account-manager.png"
cp "$root/LICENSE" "$stage/usr/share/doc/minecraft-account-manager/copyright"
size=$(du -sk "$stage/opt" | cut -f1)
cat > "$stage/DEBIAN/control" <<EOF
Package: minecraft-account-manager
Version: $version
Section: utils
Priority: optional
Architecture: amd64
Maintainer: Gau_Candy <gaulollipop@gmail.com>
Installed-Size: $size
Depends: libc6 (>= 2.35), libgcc-s1, libstdc++6, libicu70 | libicu72 | libicu74 | libicu76 | libicu78, libssl3 | libssl3t64, libfontconfig1, libfreetype6, libx11-6, libx11-xcb1, libxcb1, libxext6, libice6, libsm6, libxrandr2, libxi6, libxcursor1, libxrender1, zlib1g, xdg-utils
Homepage: https://github.com/GauCandy/Minecraft_Acccout_Manager
Description: Minecraft account, cookie, NFA token and proxy manager
 Native Linux desktop interface with Microsoft device-code login,
 cookie import, account tags, one worker per proxy and activity logs.
 Includes the .NET runtime. User data is preserved on uninstall.
EOF
find "$stage" -type d -exec chmod 755 {} +
find "$stage" -type f -exec chmod 644 {} +
chmod 755 "$stage/opt/minecraft-account-manager/MinecraftAccountManager"
dpkg-deb --root-owner-group --build "$stage" "$root/publish/MinecraftAccountManager_${version}_amd64.deb"
