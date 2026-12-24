#!/usr/bin/env bash
# Builds the Linux release of Convert Ultimator:
#   dist/convert-ultimator_<version>_amd64.deb
#   dist/ConvertUltimator-<version>-x86_64.AppImage
#   dist/SHA256SUMS-linux.txt
#
# Usage: packaging/linux/build-linux.sh [version]
#   version defaults to <Version> in Directory.Build.props.
#
# Needs: .NET 10 SDK, dpkg-deb, curl or wget, sha256sum, tar, xz.
# Set APPIMAGETOOL=/path/to/appimagetool to use a local copy instead of downloading it.
set -euo pipefail
umask 022

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "$script_dir/../.." && pwd)"

app_project="$root/src/ConvertUltimator.App/ConvertUltimator.App.csproj"
publish_dir="$root/publish/linux-x64"
dist_dir="$root/dist"
exe_name="ConvertUltimator"
pkg_name="convert-ultimator"
desktop_file="$script_dir/convert-ultimator.desktop"
icon_256="$root/assets/icon-256.png"
icon_512="$root/assets/icon-512.png"
icon_svg="$root/assets/icon.svg"
# hicolor sizes installed from assets/icon-<n>.png; a missing size is skipped with a warning.
icon_sizes="16 24 32 48 64 128 256 512"
appimagetool_url="https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage"
homepage="https://github.com/afzalwasfi/convert-ultimator"
maintainer="afzalwasfi <110922714+afzalwasfi@users.noreply.github.com>"

die() {
    printf 'ERROR: %s\n' "$*" >&2
    exit 1
}

step() {
    printf '\n==> %s\n' "$*"
}

require() {
    command -v "$1" >/dev/null 2>&1 || die "'$1' is required but was not found. $2"
}

# install_icons <prefix>: the app icon at every size in $icon_sizes, plus the SVG, into
# <prefix>/share/icons/hicolor, so menus and docks never have to scale a bitmap.
install_icons() {
    local hicolor="$1/share/icons/hicolor" n png
    for n in $icon_sizes; do
        png="$root/assets/icon-$n.png"
        if [ -f "$png" ]; then
            install -D -m 0644 "$png" "$hicolor/${n}x${n}/apps/$pkg_name.png"
        else
            printf 'WARNING: %s is missing; no %sx%s icon is installed.\n' "$png" "$n" "$n" >&2
        fi
    done
    if [ -f "$icon_svg" ]; then
        install -D -m 0644 "$icon_svg" "$hicolor/scalable/apps/$pkg_name.svg"
    else
        printf 'WARNING: %s is missing; no scalable icon is installed.\n' "$icon_svg" >&2
    fi
}

# --- Inputs -----------------------------------------------------------------

version="${1:-}"
if [ -z "$version" ]; then
    version="$(sed -n 's:.*<Version>[[:space:]]*\([^<[:space:]]*\)[[:space:]]*</Version>.*:\1:p' "$root/Directory.Build.props" | head -n 1)"
    [ -n "$version" ] || die "No <Version> found in Directory.Build.props. Pass the version as the first argument."
fi
version="${version#v}"
grep -Eq '^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?([-+][0-9A-Za-z.-]+)?$' <<< "$version" \
    || die "Version '$version' is not a valid version such as 1.2.3 or 1.2.3-beta.1."

# Debian versions without a revision may not contain '-'. '~' sorts before the release, like semver.
deb_version="$(printf '%s' "$version" | sed 's/-/~/g')"

[ -f "$app_project" ] || die "App project not found at $app_project."
[ -f "$desktop_file" ] || die "Desktop file not found at $desktop_file."
# Check the entry against the Desktop Entry Specification when the validator is installed
# (desktop-file-utils). Only a warning: older validators may not know Version=1.5 yet.
if command -v desktop-file-validate >/dev/null 2>&1; then
    desktop-file-validate "$desktop_file" \
        || printf 'WARNING: desktop-file-validate reported problems in %s (see above).\n' "$desktop_file" >&2
fi
[ -f "$root/LICENSE" ] || die "LICENSE not found at $root/LICENSE."
[ -f "$root/THIRD-PARTY-NOTICES.txt" ] || die "THIRD-PARTY-NOTICES.txt not found at $root/THIRD-PARTY-NOTICES.txt."
[ -f "$icon_256" ] || die "Icon not found at $icon_256."
[ -f "$icon_512" ] || die "Icon not found at $icon_512."

dotnet_bin="$(command -v dotnet || true)"
if [ -z "$dotnet_bin" ]; then
    for candidate in "${DOTNET_ROOT:-}/dotnet" "$HOME/.dotnet/dotnet"; do
        if [ -x "$candidate" ]; then
            dotnet_bin="$candidate"
            break
        fi
    done
fi
[ -n "$dotnet_bin" ] || die "dotnet was not found. Install the .NET 10 SDK: https://dotnet.microsoft.com/download"

require dpkg-deb "It ships with dpkg on Debian and Ubuntu."
require sha256sum "It ships with coreutils."
if ! command -v curl >/dev/null 2>&1 && ! command -v wget >/dev/null 2>&1; then
    die "curl or wget is required to download FFmpeg and appimagetool."
fi
require xz "On Debian and Ubuntu it is in the package xz-utils."

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

work_dir="$(mktemp -d)"
cleanup() {
    rm -rf "$work_dir"
}
trap cleanup EXIT

# The file name keeps the plain version: GitHub release assets may not keep '~'.
deb_file="${pkg_name}_${version}_amd64.deb"
appimage_file="ConvertUltimator-${version}-x86_64.AppImage"
sums_file="SHA256SUMS-linux.txt"

printf 'Convert Ultimator %s (linux-x64)\n' "$version"
printf 'dotnet: %s\n' "$dotnet_bin"

# --- 1. Publish ---------------------------------------------------------------

step "Publishing linux-x64 self-contained single file"
rm -rf "$publish_dir"
"$dotnet_bin" publish "$app_project" \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:DebugType=none \
    -p:PublishReadyToRun=true \
    -p:Version="$version" \
    -o "$publish_dir"

[ -f "$publish_dir/$exe_name" ] || die "Publish did not produce $publish_dir/$exe_name. Check the App project's AssemblyName."
chmod 0755 "$publish_dir/$exe_name"
# Both packages copy the publish folder, so the licences ship in the .deb and the AppImage.
install -m 0644 "$root/LICENSE" "$root/THIRD-PARTY-NOTICES.txt" "$publish_dir/"

mkdir -p "$dist_dir"
rm -f "$dist_dir/$deb_file" "$dist_dir/$appimage_file" "$dist_dir/$sums_file"

# --- 2. .deb ------------------------------------------------------------------

step "Building $deb_file"
pkg="$work_dir/deb"
install -d -m 0755 \
    "$pkg/DEBIAN" \
    "$pkg/opt/$pkg_name" \
    "$pkg/usr/bin" \
    "$pkg/usr/share/applications"

cp -R "$publish_dir/." "$pkg/opt/$pkg_name/"
chmod -R u=rwX,go=rX "$pkg/opt/$pkg_name"
chmod 0755 "$pkg/opt/$pkg_name/$exe_name"
ln -s "/opt/$pkg_name/$exe_name" "$pkg/usr/bin/$pkg_name"
install -m 0644 "$desktop_file" "$pkg/usr/share/applications/$pkg_name.desktop"
install_icons "$pkg/usr"

installed_size="$(du -sk "$pkg/opt" "$pkg/usr" | awk '{ total += $1 } END { print total }')"

# Depends:
#   .NET self-contained runtime: libc6, libgcc-s1, libstdc++6, zlib1g, libgssapi-krb5-2,
#     OpenSSL 3 (libssl3t64 on 24.04+, libssl3 on 22.04), ICU (globalization is enabled),
#     ca-certificates, tzdata.
#   Avalonia on X11: libx11-6, libice6, libsm6, libfontconfig1 (Avalonia docs) and
#     libxrandr2, libxext6, libxi6, libxcursor1, libxfixes3 (loaded by Avalonia.X11), libgl1 (GLX).
#   FFmpeg converts video and audio (only the AppImage carries its own copy). The Noto fonts are for documents in
#     scripts that the fonts in the app do not have, such as Chinese or Hindi.
cat > "$pkg/DEBIAN/control" <<EOF
Package: $pkg_name
Version: $deb_version
Architecture: amd64
Maintainer: $maintainer
Installed-Size: $installed_size
Depends: libc6, libgcc-s1, libstdc++6, zlib1g, libgssapi-krb5-2, libssl3t64 | libssl3, libicu78 | libicu76 | libicu74 | libicu72 | libicu70, ca-certificates, tzdata, libx11-6, libice6, libsm6, libfontconfig1, libxrandr2, libxext6, libxi6, libxcursor1, libxfixes3, libgl1, ffmpeg
Recommends: fonts-noto-core, fonts-noto-cjk
Section: utils
Priority: optional
Homepage: $homepage
Description: convert, resize and compress many files at once
 Convert Ultimator turns documents, pictures, video and audio into other
 formats, and makes them smaller. Drop files or whole folders on the window.
 .
 Everything happens on this computer; no file is uploaded. Originals are
 never changed.
EOF
chmod 0644 "$pkg/DEBIAN/control"

dpkg-deb -Zxz --build --root-owner-group "$pkg" "$dist_dir/$deb_file"
dpkg-deb --info "$dist_dir/$deb_file" >/dev/null

# --- 3. AppImage ----------------------------------------------------------------

step "Building $appimage_file"
appdir="$work_dir/AppDir"
install -d -m 0755 \
    "$appdir/usr/lib/$pkg_name" \
    "$appdir/usr/share/applications"

cp -R "$publish_dir/." "$appdir/usr/lib/$pkg_name/"
chmod 0755 "$appdir/usr/lib/$pkg_name/$exe_name"
# An AppImage can't ask the system for FFmpeg as the .deb does. The app looks in this folder first.
bash "$script_dir/get-ffmpeg.sh" "$appdir/usr/lib/$pkg_name/ffmpeg"

cat > "$appdir/AppRun" <<EOF
#!/bin/sh
here="\$(dirname "\$(readlink -f "\$0")")"
exec "\$here/usr/lib/$pkg_name/$exe_name" "\$@"
EOF
chmod 0755 "$appdir/AppRun"

install -m 0644 "$desktop_file" "$appdir/$pkg_name.desktop"
install -m 0644 "$desktop_file" "$appdir/usr/share/applications/$pkg_name.desktop"
install -m 0644 "$icon_256" "$appdir/$pkg_name.png"
install_icons "$appdir/usr"
ln -s "$pkg_name.png" "$appdir/.DirIcon"

appimagetool="${APPIMAGETOOL:-}"
if [ -z "$appimagetool" ]; then
    appimagetool="$work_dir/appimagetool-x86_64.AppImage"
    printf 'Downloading %s\n' "$appimagetool_url"
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL --retry 3 -o "$appimagetool" "$appimagetool_url"
    else
        wget -q -O "$appimagetool" "$appimagetool_url"
    fi
    chmod 0755 "$appimagetool"
fi
[ -x "$appimagetool" ] || die "appimagetool is not executable: $appimagetool"

# APPIMAGE_EXTRACT_AND_RUN lets appimagetool run without FUSE (CI runners, containers).
APPIMAGE_EXTRACT_AND_RUN=1 ARCH=x86_64 VERSION="$version" \
    "$appimagetool" -n "$appdir" "$dist_dir/$appimage_file"
chmod 0755 "$dist_dir/$appimage_file"

# --- 4. Checksums ---------------------------------------------------------------

step "Writing $sums_file"
(
    cd "$dist_dir"
    sha256sum "$deb_file" "$appimage_file" > "$sums_file"
)

step "Done"
ls -l "$dist_dir/$deb_file" "$dist_dir/$appimage_file" "$dist_dir/$sums_file"
