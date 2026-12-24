using System.Runtime.InteropServices;
using PDFtoImage;
using SkiaSharp;

// PDFium comes with the app for Windows and Linux, the only systems it runs on.
#pragma warning disable CA1416

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>
/// Takes a page apart with PDFium: what the slide has as text and as pictures of its own is hidden, and the rest is drawn.
/// Only to be used while <see cref="PdfPictures.Pdfium"/> is held, and never by two threads.
/// </summary>
internal sealed class PdfStage : IDisposable
{
    private const int TextKind = 1;
    private const int ImageKind = 3;
    private const int FormKind = 5;
    private const int MostObjects = 200_000;
    private const double MaxPixels = 16_000_000;

    /// <summary>Device units for each point, to ask for places in more detail than whole points.</summary>
    private const int Fine = 20;

    private readonly GCHandle _bytes;
    private readonly nint _document;

    public PdfStage(byte[] bytes)
    {
        // Asking for the pages starts PDFium and says what is wrong with a file.
        _ = Conversion.GetPageCount(bytes);
        _bytes = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        _document = Native.FPDF_LoadMemDocument64(_bytes.AddrOfPinnedObject(), (nuint)bytes.Length, null);
        if (_document == 0)
        {
            _bytes.Free();
            throw new ConversionException(PdfSource.Damaged);
        }
    }

    public void Dispose()
    {
        Native.FPDF_CloseDocument(_document);
        _bytes.Free();
    }

    /// <param name="turn">Clockwise degrees that make its text upright.</param>
    public Sheet Open(int number, int turn)
    {
        var page = Native.FPDF_LoadPage(_document, number - 1);
        return page == 0 ? throw new ConversionException(PdfSource.Damaged) : new Sheet(page, turn / 90);
    }

    internal sealed class Sheet : IDisposable
    {
        private readonly nint _page;
        private readonly int _turn;
        private readonly List<Part> _parts = [];

        public Sheet(nint page, int turn)
        {
            (_page, _turn) = (page, turn);
            var (w, h) = (Native.FPDF_GetPageWidthF(page), Native.FPDF_GetPageHeightF(page));
            (Width, Height) = turn is 1 or 3 ? (h, w) : (w, h);
            var left = MostObjects;
            var count = Native.FPDFPage_CountObjects(page);
            for (var i = 0; i < count && left > 0; i++)
            {
                Add(Native.FPDFPage_GetObject(page, i), Matrix.Same, true, 0, ref left);
            }
        }

        private sealed record Part(nint Object, int Kind, Box Box, bool Upright, bool Top, bool Slanted)
        {
            public bool Hidden { get; set; }
        }

        public double Width { get; }

        public double Height { get; }

        public void Dispose() => Native.FPDF_ClosePage(_page);

        private void Add(nint item, Matrix outer, bool top, int depth, ref int left)
        {
            left--;
            if (item == 0 || !Native.FPDFPageObj_GetMatrix(item, out var own))
            {
                return;
            }

            var kind = Native.FPDFPageObj_GetType(item);
            if (kind == FormKind && depth < 8)
            {
                var inner = own.Then(outer);
                var count = Native.FPDFFormObj_CountObjects(item);
                for (var i = 0; i < count && left > 0; i++)
                {
                    Add(Native.FPDFFormObj_GetObject(item, (uint)i), inner, false, depth + 1, ref left);
                }

                return;
            }

            if (!Native.FPDFPageObj_GetBounds(item, out var l, out var b, out var r, out var t))
            {
                return;
            }

            Span<(double X, double Y)> corners = [Device(outer.Point(l, b)), Device(outer.Point(r, b)), Device(outer.Point(l, t)), Device(outer.Point(r, t))];
            var box = new Box(double.MaxValue, double.MaxValue, double.MinValue, double.MinValue);
            foreach (var (x, y) in corners)
            {
                box = box.Union(new Box(x, y, x, y));
            }

            // The direction letters are set in, as it is seen on the page.
            var whole = own.Then(outer);
            var length = Math.Max(1e-9, Math.Sqrt((whole.A * whole.A) + (whole.B * whole.B)));
            var (from, to) = (Device((0, 0)), Device((whole.A / length * 1000, whole.B / length * 1000)));
            var upright = to.X > from.X && Math.Abs(to.Y - from.Y) <= (0.1 * (to.X - from.X)) + 0.1;
            var slanted = Math.Abs(whole.B) < 0.01 * Math.Abs(whole.A) && whole.C * Math.Sign(whole.D) > 0.15 * Math.Abs(whole.D);
            _parts.Add(new Part(item, kind, box, upright, top, slanted));
        }

        private (double X, double Y) Device((double X, double Y) p)
        {
            Native.FPDF_PageToDevice(_page, 0, 0, (int)Math.Round(Width * Fine), (int)Math.Round(Height * Fine), _turn, p.X, p.Y, out var x, out var y);
            return (x / (double)Fine, y / (double)Fine);
        }

        /// <summary>
        /// Hides the text that the letters were read from. Text without any of the letters stays, so nothing gets lost.
        /// </summary>
        /// <param name="unreadable">Letters nobody can name. What they belong to stays part of the drawing.</param>
        /// <returns>The letters that are still to be seen in the drawing.</returns>
        public HashSet<Glyph> HideText(IReadOnlyList<Glyph> glyphs, IReadOnlyList<Glyph> unreadable)
        {
            var still = new HashSet<Glyph>();
            var rows = glyphs.Concat(unreadable).Where(g => !g.IsSpace).GroupBy(g => (int)Math.Floor(Middle(g) / 20)).ToDictionary(g => g.Key, g => g.ToList());
            var bad = unreadable.ToHashSet();
            foreach (var part in _parts.Where(p => p.Kind == TextKind))
            {
                var inside = new List<Glyph>();
                var area = part.Box.Grow(1);
                for (var row = (int)Math.Floor(area.Top / 20); row <= Math.Min((int)Math.Floor(area.Bottom / 20), 2000); row++)
                {
                    if (rows.TryGetValue(row, out var some))
                    {
                        inside.AddRange(some.Where(g => area.Contains(g.Center, Middle(g))));
                    }
                }

                if (part.Upright && inside.Count > 0 && !inside.Exists(bad.Contains))
                {
                    Hide(part);
                    foreach (var glyph in inside.Where(g => part.Slanted && !g.Style.Italic))
                    {
                        // Leaned over because the font has no italic letters of its own.
                        glyph.Style = glyph.Style with { Italic = true };
                    }
                }
                else if (part.Upright)
                {
                    still.UnionWith(inside);
                }
            }

            return still;

            static double Middle(Glyph g) => g.Baseline - (0.3 * g.Size);
        }

        /// <summary>Pictures that nothing is drawn over, so they can be moved without leaving a hole or losing something.</summary>
        public List<(Box Box, byte[] Bytes)> TakePictures(int most)
        {
            var found = new List<(Box, byte[])>();
            var page = new Box(0, 0, Width, Height);
            for (var i = _parts.Count - 1; i >= 0 && found.Count < most; i--)
            {
                var part = _parts[i];
                if (part.Kind != ImageKind || !part.Top || part.Hidden)
                {
                    continue;
                }

                var box = new Box(Math.Max(0, part.Box.Left), Math.Max(0, part.Box.Top), Math.Min(Width, part.Box.Right), Math.Min(Height, part.Box.Bottom));
                if (box.Width < 12 || box.Height < 12 || box.Area > 0.9 * page.Area || _parts.Skip(i + 1).Any(p => !p.Hidden && p.Box.Touches(box.Grow(-0.5))))
                {
                    continue;
                }

                var dpi = Native.FPDFImageObj_GetImagePixelSize(part.Object, out var wide, out var high) ? Math.Clamp(Math.Max(wide / (box.Width / 72), high / (box.Height / 72)), 96, 220) : 150;
                found.Add((box, Draw(box, dpi)));
                Hide(part);
            }

            found.Reverse();
            return found;
        }

        private static void Hide(Part part)
        {
            Native.FPDFPageObj_SetIsActive(part.Object, false);
            part.Hidden = true;
        }

        /// <summary>Everything that isn't hidden, or a plain colour when there is nothing else to see.</summary>
        public (byte[]? Bytes, SKColor Color) DrawRest(double dpi, bool notes)
        {
            using var bitmap = Bitmap(new Box(0, 0, Width, Height), dpi, notes);
            var pixels = MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan());
            var first = pixels[0];
            return pixels.IndexOfAnyExcept(first) < 0 ? (null, bitmap.GetPixel(0, 0).WithAlpha(255)) : (Pack(bitmap), SKColors.White);
        }

        private byte[] Draw(Box area, double dpi)
        {
            using var bitmap = Bitmap(area, dpi, false);
            return Pack(bitmap);
        }

        /// <summary>Flat drawings are small and sharp as PNG; photos are far smaller as JPEG.</summary>
        private static byte[] Pack(SKBitmap bitmap)
        {
            using var pixels = bitmap.PeekPixels();
            using var png = pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Up, 6)) ?? throw new ConversionException("This page could not be drawn.");
            if (png.Size < 150_000)
            {
                return png.ToArray();
            }

            using var jpeg = pixels.Encode(new SKJpegEncoderOptions(90, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore));
            return (jpeg is not null && jpeg.Size * 2 < png.Size ? jpeg : png).ToArray();
        }

        private SKBitmap Bitmap(Box area, double dpi, bool notes)
        {
            var scale = Math.Min(dpi / 72, Math.Sqrt(MaxPixels / Math.Max(1, area.Area)));
            var (w, h) = (Math.Max(1, (int)Math.Round(area.Width * scale)), Math.Max(1, (int)Math.Round(area.Height * scale)));
            var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
            bitmap.Erase(SKColors.White);

            // 3 is BGRx, in the memory of the bitmap itself.
            var target = Native.FPDFBitmap_CreateEx(w, h, 3, bitmap.GetPixels(), bitmap.RowBytes);
            if (target == 0)
            {
                bitmap.Dispose();
                throw new ConversionException("This page could not be drawn.");
            }

            Native.FPDF_RenderPageBitmap(target, _page, (int)Math.Round(-area.Left * scale), (int)Math.Round(-area.Top * scale), (int)Math.Round(Width * scale), (int)Math.Round(Height * scale), _turn, notes ? 1 : 0);
            Native.FPDFBitmap_Destroy(target);

            // The fourth byte means nothing to PDFium but has to be the same everywhere to compare colours.
            foreach (ref var pixel in MemoryMarshal.Cast<byte, uint>(bitmap.GetPixelSpan()))
            {
                pixel |= 0xFF000000;
            }

            return bitmap;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Matrix(float A, float B, float C, float D, float E, float F)
    {
        public static readonly Matrix Same = new(1, 0, 0, 1, 0, 0);

        public (double X, double Y) Point(double x, double y) => ((A * x) + (C * y) + E, (B * x) + (D * y) + F);

        public Matrix Then(Matrix o) => new(
            (A * o.A) + (B * o.C), (A * o.B) + (B * o.D), (C * o.A) + (D * o.C), (C * o.B) + (D * o.D), (E * o.A) + (F * o.C) + o.E, (E * o.B) + (F * o.D) + o.F);
    }

    /// <summary>The functions PDFtoImage doesn't offer, from the library it brings.</summary>
    private static class Native
    {
        private const string Lib = "pdfium";

        [DllImport(Lib, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern nint FPDF_LoadMemDocument64(nint data, nuint size, string? password);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern void FPDF_CloseDocument(nint document);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern nint FPDF_LoadPage(nint document, int index);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern void FPDF_ClosePage(nint page);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern float FPDF_GetPageWidthF(nint page);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern float FPDF_GetPageHeightF(nint page);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern int FPDFPage_CountObjects(nint page);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern nint FPDFPage_GetObject(nint page, int index);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern int FPDFFormObj_CountObjects(nint form);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern nint FPDFFormObj_GetObject(nint form, uint index);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern int FPDFPageObj_GetType(nint item);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern bool FPDFPageObj_GetMatrix(nint item, out Matrix matrix);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern bool FPDFPageObj_GetBounds(nint item, out float left, out float bottom, out float right, out float top);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern bool FPDFPageObj_SetIsActive(nint item, [MarshalAs(UnmanagedType.Bool)] bool active);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern bool FPDFImageObj_GetImagePixelSize(nint image, out uint width, out uint height);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern bool FPDF_PageToDevice(nint page, int x, int y, int width, int height, int turn, double pageX, double pageY, out int deviceX, out int deviceY);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern nint FPDFBitmap_CreateEx(int width, int height, int format, nint data, int stride);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern void FPDFBitmap_Destroy(nint bitmap);

        [DllImport(Lib)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
        public static extern void FPDF_RenderPageBitmap(nint bitmap, nint page, int x, int y, int width, int height, int turn, int flags);
    }
}
