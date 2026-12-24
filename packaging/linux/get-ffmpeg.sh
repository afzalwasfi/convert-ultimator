#!/usr/bin/env bash
# Puts the FFmpeg programs that ship in the AppImage into a folder.
# Usage: packaging/linux/get-ffmpeg.sh <folder>    (it is emptied first)
#
# The download is one fixed build, kept in artifacts/ffmpeg and checked against its SHA-256
# every time before anything is taken out of it. It needs glibc 2.28 or newer.
#
# To update: change the three values together, then the FFmpeg section of THIRD-PARTY-NOTICES.txt.
# Pick the last build of a month: BtbN deletes the others after two weeks, and these after two years.
set -euo pipefail

tag="autobuild-2026-11-30-12-45"
name="ffmpeg-n9.1-7-gb19b76de55-linux64-gpl-9.1"
sha256="1baa4ab43583a6c9882e7c7e61ed3bf16f8f09254c9a4265d616c30fe1fdf173"

url="https://github.com/BtbN/FFmpeg-Builds/releases/download/$tag/$name.tar.xz"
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

if ! good "$archive"; then
    mkdir -p "$cache"
    printf 'Downloading %s\n' "$url"
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL --retry 3 -o "$archive.part" "$url"
    else
        wget -q -O "$archive.part" "$url"
    fi
    good "$archive.part" || { rm -f "$archive.part"; die "$url does not have the expected SHA-256 $sha256."; }
    mv -f "$archive.part" "$archive"
fi

rm -rf "$dest"
mkdir -p "$dest"
tar -xJf "$archive" -C "$dest" --strip-components=2 "$name/bin/ffmpeg" "$name/bin/ffprobe"
tar -xJf "$archive" -C "$dest" --strip-components=1 "$name/LICENSE.txt"
chmod 0755 "$dest/ffmpeg" "$dest/ffprobe"
chmod 0644 "$dest/LICENSE.txt"

# The unit tests on Linux use the system's FFmpeg, so make sure that this build has all that the app asks for.
# The lists are read first: with pipefail, a grep that stops early would make ffmpeg fail.
has() {
    local kind="$1" list item
    shift
    list="$("$dest/ffmpeg" -hide_banner "-$kind")"
    for item in "$@"; do
        grep -Eq "^ *[A-Z.|]+ +$item( |$)" <<< "$list" || die "This FFmpeg has no $item in its $kind."
    done
}
has encoders libx264 libvpx-vp9 libtheora mpeg4 wmv2 mpeg2video gif png \
    aac libmp3lame mp2 ac3 libopus libvorbis wmav2 flac pcm_s16le pcm_s24le pcm_s16be pcm_s24be \
    mov_text subrip webvtt
has filters scale crop setsar fps format bwdif zscale tonemap palettegen paletteuse aresample
has muxers mp4 mov matroska webm avi asf flv vob mpegts 3gp ogv gif image2 mp3 wav ipod adts flac ogg opus aiff ac3
"$dest/ffprobe" -v error -version >/dev/null
printf 'FFmpeg is in %s\n' "$dest"