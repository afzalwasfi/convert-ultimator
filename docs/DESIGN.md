# Design

A tool that looks like the carton blank recording media used to come in: one flat orange band, plain labels, and one flat colour for each kind of content. It shares its type, grid and calm with App Ultimator and Driver Ultimator, and has its own colour, mark and layout.

## Colors

Defined in `src/ConvertUltimator.App/Styles/Tokens.axaml`. Orange means "act here". The four kind colours only ever say what kind of file something is.

| Role | Light | Dark |
| --- | --- | --- |
| Band across the top | `#C23C00` | `#8A2D05` |
| Accent | `#C23C00` | `#FF9A63` |
| Page | `#F1F3F4` | `#131517` |
| Panel | `#FFFFFF` | `#1C1F22` |
| Ink | `#16191C` | `#ECEEF0` |
| Muted ink | `#565E66` | `#A3ABB3` |
| Images | `#1F6FB2` | `#5FA9E6` |
| Video | `#7B3F98` | `#C08ADB` |
| Audio | `#0B7A70` | `#4FC2B4` |
| Documents | `#7E6200` | `#D6B24A` |
| Done | `#0B6B4C` | `#6FD3AC` |
| Failed | `#B0122F` | `#FF8D9B` |

Text keeps at least 4.5:1 on every surface it is used on. Kinds and states always come with an icon and words. Fluent2 shifts the lightness of its accent, so the palette inputs in `App.axaml` are pre-compensated to land on the values above.

## Type, space, shape

IBM Plex Sans only: display 28, title 20, subtitle 16, body 14, caption 12, set in `Styles/Controls.axaml` and never inline. Tabular figures for sizes and counts. Spacing 4, 8, 12, 16, 24, 32. Radii of 4 (controls) and 8 (surfaces). Only the format list floats, so only it has a shadow.

## Window

Three parts, top to bottom:

1. **The band**: the mark, the three jobs, add files, add folder, settings.
2. **The lanes**, with the options beside them. Each kind of file is a lane with its own target format. One lane is open at a time and takes the room that is left, so every header stays in sight.
3. **The deck**: the tape, what the batch adds up to, and the one main button, which says what it will do.

Below 760 px the options take the place of the lanes and a button switches between them. Below 640 px the buttons go under the numbers. With large text the messages scroll away with the lanes, so the files keep their room.

## The tape

The bar in the deck is the batch as a length of tape: one band for each kind, as long as its share. It fills while files are converted. At the end it winds up to the size of the results, and the empty track is the space that was saved. Every kind keeps a visible sliver, however small its files are.

## Rows

52 px high and virtualised. Left: a preview, or the sign of its kind, then the name and where the file is. Right: what it becomes and its size, later the new size and the change. A reason takes the place of the folder when something went wrong or nothing will happen.

## Motion

Short and only where something changes: 120 ms for a press, 160 to 180 ms for the format list, messages and settings, 420 ms once when the tape winds up. Keyboard focus never animates. "Reduce motion" follows the system and turns all of it off.

## Words

Sentence case, plain verbs, no jargon. A button names its result: "Convert 42 files", "Join 3 files into one PDF", "Set up LibreOffice". That the originals are never changed is said once, under the choice of folder, and in the empty window.
