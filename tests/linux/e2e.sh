#!/usr/bin/env bash
# Converts real files with an installed package (CI). Usage: e2e.sh <command>
# This script makes and checks files with the system's FFmpeg. With HIDE_FFMPEG=1 the app itself can't find that one.
set -euo pipefail
app="$1"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
in="$work/my files"
mkdir -p "$in/holiday"
ffmpeg -v error -f lavfi -i testsrc2=size=1600x1200 -frames:v 1 "$in/holiday/photo one.png"
ffmpeg -v error -f lavfi -i testsrc2=size=1600x1200 -frames:v 1 "$in/photo.jpg"
ffmpeg -v error -f lavfi -i testsrc2=size=640x360:rate=25 -f lavfi -i sine=frequency=440 -t 2 -c:v libx264 -c:a aac "$in/clip.mov"
printf '# Title\n\nFirst paragraph with **bold** text.\n\n- one\n- two\n' > "$in/note.md"
before="$(find "$in" -type f -exec sha256sum {} + | sort)"

app_path="$PATH"
if [ "${HIDE_FFMPEG:-}" = 1 ]; then
    # A folder with links to every program except these two, used as the app's whole PATH.
    app_path="$work/bin"
    mkdir "$app_path"
    IFS=: read -ra folders <<< "$PATH"
    for folder in "${folders[@]}"; do
        [ -d "$folder" ] || continue
        # ln keeps the first of a name, as PATH does, and complains about the others.
        find -L "$folder" -maxdepth 1 -type f -executable -exec ln -s -t "$app_path" {} + 2>/dev/null || true
    done
    rm -f "$app_path/ffmpeg" "$app_path/ffprobe"
    if (PATH="$app_path"; command -v ffmpeg || command -v ffprobe); then echo "FAILED: FFmpeg is not hidden"; exit 1; fi
    echo "ok: the system's FFmpeg is hidden from the app"
fi
run() { PATH="$app_path" "$app" "$@"; }

codec() { ffprobe -v error -select_streams "$1" -show_entries stream=codec_name,width -of csv=p=0 "$2"; }
check() { if [ "$1" = "$2" ]; then echo "ok: $3"; else echo "FAILED: $3: got '$1', expected '$2'"; exit 1; fi; }

echo "== a whole folder of pictures"
mkdir "$work/pictures"; cp -r "$in/holiday" "$in/photo.jpg" "$work/pictures/"
run convert "$work/pictures" --to webp --resize 800x800 --out "$work/web"
check "$(codec v "$work/web/holiday/photo one.webp")" "webp,800" "subfolder kept, resized"
check "$(find "$work/web" -name '*.webp' | wc -l)" 2 "both pictures"

echo "== video and sound"
run convert "$in/clip.mov" --to mp4 --out "$work/out"
run convert "$in/clip.mov" --to mp3 --out "$work/out"
check "$(codec v "$work/out/clip.mp4")" "h264,640" "mp4"
check "$(codec a "$work/out/clip.mp3")" "mp3" "mp3"

echo "== documents"
run convert "$in/note.md" --to docx --out "$work/out"
run convert "$work/out/note.docx" --to pdf --out "$work/out"
run convert "$work/out/note.pdf" --to txt --out "$work/out"
grep -q "First paragraph with bold text" "$work/out/note.txt" && echo "ok: text survives md, docx, pdf, txt"
run convert "$work/out/note.pdf" --to docx --out "$work/again"
test -s "$work/again/note.docx" && echo "ok: pdf to docx"
run convert "$work/out/note.pdf" --to pptx --out "$work/slides"
run convert "$work/slides/note.pptx" --to pdf --out "$work/slides"
run convert "$work/slides/note.pdf" --to txt --out "$work/slides"
grep -q "First paragraph with bold text" "$work/slides/note.txt" && echo "ok: pdf to pptx"

echo "== office files, by the app alone"
if command -v soffice libreoffice; then echo "FAILED: LibreOffice is installed, so this proves nothing"; exit 1; fi
samples="$(dirname "$0")/../ConvertUltimator.Tests/Fixtures/Office"
says() { run convert "$1" --to txt --out "$2"; grep -q "$3" "$2/$(basename "${1%.*}").txt" || { echo "FAILED: $1 does not say '$3'"; exit 1; }; echo "ok: $(basename "$1") says '$3'"; }
for pair in "doc docx Quarterly" "doc odt Quarterly" "doc rtf Quarterly" "xls xlsx Apples" "xls ods Apples" "ppt pptx Opening" "ppt odp Opening"; do
    read -r from to word <<< "$pair"
    run convert "$samples/sample.$from" --to "$to" --out "$work/office/$from"
    run convert "$work/office/$from/sample.$to" --to pdf --out "$work/office/$from-$to"
    says "$work/office/$from-$to/sample.pdf" "$work/office/$from-$to/text" "$word"
done

echo "== smaller"
run compress "$in/photo.jpg" --out "$work/small"
[ "$(stat -c %s "$work/small/photo.jpg")" -lt "$(stat -c %s "$in/photo.jpg")" ] && echo "ok: smaller"

check "$(find "$in" -type f -exec sha256sum {} + | sort)" "$before" "originals untouched"
