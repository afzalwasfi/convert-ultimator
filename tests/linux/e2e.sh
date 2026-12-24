#!/usr/bin/env bash
# Converts real files with an installed package (CI). Usage: e2e.sh <command>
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

codec() { ffprobe -v error -select_streams "$1" -show_entries stream=codec_name,width -of csv=p=0 "$2"; }
check() { if [ "$1" = "$2" ]; then echo "ok: $3"; else echo "FAILED: $3: got '$1', expected '$2'"; exit 1; fi; }

echo "== a whole folder of pictures"
mkdir "$work/pictures"; cp -r "$in/holiday" "$in/photo.jpg" "$work/pictures/"
"$app" convert "$work/pictures" --to webp --resize 800x800 --out "$work/web"
check "$(codec v "$work/web/holiday/photo one.webp")" "webp,800" "subfolder kept, resized"
check "$(find "$work/web" -name '*.webp' | wc -l)" 2 "both pictures"

echo "== video and sound"
"$app" convert "$in/clip.mov" --to mp4 --out "$work/out"
"$app" convert "$in/clip.mov" --to mp3 --out "$work/out"
check "$(codec v "$work/out/clip.mp4")" "h264,640" "mp4"
check "$(codec a "$work/out/clip.mp3")" "mp3" "mp3"

echo "== documents"
"$app" convert "$in/note.md" --to docx --out "$work/out"
"$app" convert "$work/out/note.docx" --to pdf --out "$work/out"
"$app" convert "$work/out/note.pdf" --to txt --out "$work/out"
grep -q "First paragraph with bold text" "$work/out/note.txt" && echo "ok: text survives md, docx, pdf, txt"
"$app" convert "$work/out/note.pdf" --to docx --out "$work/again"
test -s "$work/again/note.docx" && echo "ok: pdf to docx"

echo "== smaller"
"$app" compress "$in/photo.jpg" --out "$work/small"
[ "$(stat -c %s "$work/small/photo.jpg")" -lt "$(stat -c %s "$in/photo.jpg")" ] && echo "ok: smaller"

check "$(find "$in" -type f -exec sha256sum {} + | sort)" "$before" "originals untouched"
