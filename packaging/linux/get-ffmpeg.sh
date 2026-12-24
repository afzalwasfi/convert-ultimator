#!/usr/bin/env bash
# Puts the FFmpeg programs that ship in the Linux packages into a folder.
# Usage: packaging/linux/get-ffmpeg.sh <folder>    (it is emptied first; the programs go into its bin folder)
#
# The download is one fixed build, kept in artifacts/ffmpeg and checked against its SHA-256
# every time before anything is taken out of it. It needs glibc 2.28 or newer.
#
# To update: change the three values together, the same in packaging/windows/get-ffmpeg.ps1, then the FFmpeg
# section of THIRD-PARTY-NOTICES.txt. Pick the last build of a month: BtbN deletes the others after two weeks,
# and these after about two years.
set -euo pipefail

tag="autobuild-2026-11-30-12-45"
version="n9.1-7-gb19b76de55"
sha256="85073619134aceab23f39b27e60fc7fed27a59e15b40ad12555b172bf4b595a5"

name="ffmpeg-$version-linux64-gpl-shared-9.1"
# The second is a copy of our own, for when the first is gone. The checksum is the same for both.
urls=(
    "https://github.com/BtbN/FFmpeg-Builds/releases/download/$tag/$name.tar.xz"
    "https://github.com/afzalwasfi/convert-ultimator/releases/download/ffmpeg-$version/$name.tar.xz"
)
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cache="$root/artifacts/ffmpeg"
archive="$cache/$name.tar.xz"
dest="${1:?Usage: get-ffmpeg.sh <folder>}"

die() {
    printf 'ERROR: %s\n' "$*" >&2
    exit 1
}

good() {
    [ -f "$1" ] && printf '%s  %s\n' "$sha256" "$1" | sha256sum -c --status -
}

fetch() {
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL --retry 3 -o "$2" "$1"
    else
        wget -q -O "$2" "$1"
    fi
}

if ! good "$archive"; then
    mkdir -p "$cache"
    for url in "${urls[@]}"; do
        printf 'Downloading %s\n' "$url"
        if fetch "$url" "$archive.part" && good "$archive.part"; then
            mv -f "$archive.part" "$archive"
            break
        fi
        printf 'WARNING: that failed, or the file does not have the expected SHA-256.\n' >&2
        rm -f "$archive.part"
    done
    good "$archive" || die "FFmpeg could not be downloaded from any of its addresses."
fi

# The programs look for the libraries they share in ../lib, under their short names (libavcodec.so.63).
rm -rf "$dest"
mkdir -p "$dest"
tar -xJf "$archive" -C "$dest" --strip-components=1 --wildcards \
    "$name/bin/ffmpeg" "$name/bin/ffprobe" "$name/lib/lib*.so.*" "$name/LICENSE.txt"
chmod 0755 "$dest/bin/ffmpeg" "$dest/bin/ffprobe"
chmod 0644 "$dest/LICENSE.txt"

# The unit tests on Linux use the system's FFmpeg, so make sure that this build has all that the app asks for.
# The lists are read first: with pipefail, a grep that stops early would make ffmpeg fail.
has() {
    local kind="$1" list item
    shift
    list="$("$dest/bin/ffmpeg" -hide_banner "-$kind")"
    for item in "$@"; do
        grep -Eq "^ *[A-Z.|]+ +$item( |$)" <<< "$list" || die "This FFmpeg has no $item in its $kind."
    done
}
has encoders libx264 libvpx-vp9 libtheora mpeg4 wmv2 mpeg2video gif png \
    aac libmp3lame mp2 ac3 libopus libvorbis wmav2 flac pcm_s16le pcm_s24le pcm_s16be pcm_s24be \
    mov_text subrip webvtt
has filters scale crop setsar fps format bwdif zscale tonemap palettegen paletteuse aresample
has muxers mp4 mov matroska webm avi asf flv vob mpegts 3gp ogv gif image2 mp3 wav ipod adts flac ogg opus aiff ac3
"$dest/bin/ffprobe" -v error -version >/dev/null
printf 'FFmpeg is in %s\n' "$dest"