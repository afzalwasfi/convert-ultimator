# Security policy

Convert Ultimator opens files from anywhere, so a file that can harm it or your computer is taken seriously.

## Supported versions

Only the [latest release](https://github.com/afzalwasfi/convert-ultimator/releases/latest) gets security fixes. Please check that the problem is still there before you report it.

## Reporting a vulnerability

Please **do not** open a public issue for a security problem. Report it privately:

1. Open the repository's [Security tab](https://github.com/afzalwasfi/convert-ultimator/security).
2. Click **Report a vulnerability**.
3. Describe the problem, the version and system, and how to repeat it. A sample file helps, as long as it holds nothing private.

You'll get a reply as soon as possible. Once a fix is released, the advisory is published and you are credited, unless you prefer not to be.

## What the app promises

- Your files stay on your computer. Converting uses no network, and nothing is uploaded.
- Your original files are only read. Results get a free name, so nothing is overwritten.
- A document, picture or video can't make the app open other files or web addresses, and macros are never run.

## In scope

- Any file that breaks one of these promises, runs code, or writes outside the folder you chose.
- A small file that uses up all memory or disk space, or keeps the app busy for ever.
- The release packages: the Windows setup and portable zip, the `.deb` and the AppImage, and the workflows that build them.

## Out of scope

- Problems in the libraries and in FFmpeg themselves, unless the app uses them unsafely. Report those to their projects; if a fix is out and the app doesn't have it yet, do tell us.
- The Windows SmartScreen warning on the unsigned setup. This is known.
