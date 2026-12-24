<div align="center">

<img src="assets/icon-256.png" width="128" alt="Convert Ultimator icon">

# Convert Ultimator

**Converts, compresses and resizes documents, pictures, video and audio. Many files at once, on your own computer.**

[![CI](https://img.shields.io/github/actions/workflow/status/afzalwasfi/convert-ultimator/ci.yml?branch=main&label=CI)](https://github.com/afzalwasfi/convert-ultimator/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/afzalwasfi/convert-ultimator?label=release)](https://github.com/afzalwasfi/convert-ultimator/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue)](LICENSE)
[![Platform: Windows | Linux](https://img.shields.io/badge/platform-Windows%20%7C%20Linux-C23B00)](#download)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshot-dark.png">
  <img src="docs/screenshot-light.png" alt="A folder with pictures, videos, songs and documents, each kind with its own target format, and a button that says Convert 45 files" width="900">
</picture>

</div>

Drop files or a whole folder on the window, choose what they should become, and convert them all with one click. Photos, videos, songs and documents can go in together; each kind gets its own format. Nothing is uploaded, and your originals are never changed. It's free and open source, with no account, ads or telemetry.

## Download

Get the files from the [latest release](https://github.com/afzalwasfi/convert-ultimator/releases/latest).

| System | File | Notes |
| --- | --- | --- |
| Windows 10 and 11 (x64) | `ConvertUltimator-Setup-<version>-win-x64.exe` | Installer. Doesn't need administrator rights. |
| Windows 10 and 11 (x64) | `ConvertUltimator-<version>-win-x64-portable.zip` | Unzip and run `ConvertUltimator.exe`. |
| Ubuntu 22.04+, Debian 12+ (x64) | `convert-ultimator_<version>_amd64.deb` | `sudo apt install ./convert-ultimator_<version>_amd64.deb` |
| Other Linux (x64) | `ConvertUltimator-<version>-x86_64.AppImage` | `chmod +x` it, then run it. |

Windows may say "Windows protected your PC", because the installer isn't code-signed. Compare the file with `SHA256SUMS.txt` from the same release, then choose **More info** and **Run anyway**.

Everything works straight away. You don't need Microsoft Office, LibreOffice or any other program.

On Linux, documents in Chinese, Japanese, Korean or Hindi need a font for that language on the computer. The `.deb` recommends the Noto fonts to `apt`; with the AppImage, install `fonts-noto-core` and `fonts-noto-cjk` yourself if they are missing.

## What it does

- **Convert** to another format, a whole folder at a time. Subfolders are kept.
- **Compress** pictures, video, audio, PDFs and office files. Choose a quality, or a size to stay under, such as 10 MB. If a file can't get smaller, nothing is saved.
- **Resize images** to a size or a percentage, by fitting or cropping. Pictures are never enlarged when fitting.
- **Join** pictures or PDFs into one PDF.
- **Remove location and camera details** from photos.

### PDF to Word you can edit

Many converters put every line of a PDF in its own text box. Convert Ultimator rebuilds the document: paragraphs, headings, lists, tables, columns, headers and footers, links and pictures, including Arabic, Urdu, Hebrew and Chinese text.

Scanned pages have no text in them, so they stay pictures. Reading scans (OCR) isn't built in.

### PDF to PowerPoint

Every page becomes a slide that looks like it. Text goes into text boxes you can edit, and pictures can be moved. Lines, charts and other drawings become the slide's background, and tables are text boxes over their drawn lines.

## Formats

| Kind | From | To |
| --- | --- | --- |
| PDF | PDF | DOCX, PPTX, RTF, TXT, HTML, MD, JPG, PNG, WebP, TIFF; its tables to XLSX and CSV |
| Text documents | DOCX, DOC, ODT, RTF, TXT, HTML, MD, EPUB | DOCX, ODT, RTF, TXT, HTML, MD, EPUB, PDF, JPG, PNG, WebP, TIFF |
| Spreadsheets | XLSX, XLS, ODS, CSV, TSV | each other, PDF, HTML, MD |
| Presentations | PPTX, PPT, ODP | PPTX, ODP, PDF, JPG, PNG, WebP, TIFF |
| Images | JPG, PNG, WebP, AVIF, HEIC, GIF, BMP, TIFF, ICO, SVG, PSD, JXL, JP2, TGA, DNG | JPG, PNG, WebP, AVIF, GIF, BMP, TIFF, ICO, JXL, JP2, TGA, PDF |
| Video | MP4, MOV, MKV, WebM, AVI, WMV, FLV, MPG, TS, 3GP, OGV | each other, animated GIF, any audio format below |
| Audio | MP3, WAV, M4A, AAC, FLAC, OGG, Opus, WMA, AIFF, AC3, AMR | each other, except AMR |

Animated GIFs also become MP4 or WebM. Other camera RAW files (CR2, CR3, NEF, ARW and more) can be opened too, but haven't been tested with real photos yet.

## Speed

Measured times. Yours depend on your computer and your files:

| Job | Time |
| --- | --- |
| 200 generated photos of 12 megapixels to JPG, 1920 pixels wide | about 17 s |
| 143 real Word, Excel and PowerPoint files to PDF | about 16 s |
| PDF of 200 pages to Word | 2 to 7 s |
| MOV to MP4, 720p | under a second; the video is copied without loss when it fits |
| 16 songs of 3 minutes, WAV to MP3 | 13 to 20 s |

## In the terminal

```bash
convert-ultimator convert holiday/ --to webp --resize 1920x1080 --out web/
convert-ultimator convert report.pdf --to docx
convert-ultimator convert scans/ --to pdf --merge
convert-ultimator compress video.mp4 --max-size 10MB
convert-ultimator formats heic
```

`--json` prints the result for scripts. On Windows the program is `ConvertUltimator.exe` in the install folder.

## Your files

- Originals are only read. Results get a free name, such as `photo (2).jpg`, so nothing is overwritten.
- Everything runs on your computer. The app never goes online.
- Files are treated as untrusted: the converters are set up not to load other files or web pages that a document or picture points to. Passwords aren't bypassed; a locked file is reported as locked.

## Build it yourself

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
git clone https://github.com/afzalwasfi/convert-ultimator.git
cd convert-ultimator
dotnet test
dotnet run --project src/ConvertUltimator.App
```

`build.ps1` makes the Windows installer (needs [Inno Setup 6](https://jrsoftware.org/isdl.php)), and `packaging/linux/build-linux.sh` makes the `.deb` and AppImage. See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[MIT](LICENSE). The libraries it uses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). Video and audio are converted by [FFmpeg](https://ffmpeg.org), a separate program under the GNU GPL that comes with the app; the same file says where its source is.
