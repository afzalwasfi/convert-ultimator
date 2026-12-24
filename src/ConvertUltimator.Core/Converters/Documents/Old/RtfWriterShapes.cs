using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using ConvertUltimator.Core.Converters.Documents.Old.Art;
using ConvertUltimator.Core.Converters.Documents.Words;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old;

// Pictures, shapes, boxes and groups.
internal sealed partial class RtfWriter
{
    private static long Emu(float points) => (long)(Math.Clamp(points, -20_000, 20_000) * 12700);

    private static string Set(string name, long value) => string.Create(CultureInfo.InvariantCulture, $"{{\\sp{{\\sn {name}}}{{\\sv {value}}}}}");

    private static int Color(SKColor color) => color.Red | (color.Green << 8) | (color.Blue << 16);

    private static long Turned(float degrees) => (long)Math.Round((((degrees % 360) + 360) % 360) * 65536);

    /// <summary>A picture that stands in the text like a letter.</summary>
    private bool Picture(PicturePiece picture)
    {
        var settings = new StringBuilder();
        if (picture.Alt.Length > 0)
        {
            settings.Append("{\\sp{\\sn wzDescription}{\\sv ").Append(RtfWriterLooks.Escape(picture.Alt.Length > 1000 ? picture.Alt[..1000] : picture.Alt)).Append("}}");
        }

        settings.Append(picture.Turn % 360 != 0 ? Set("rotation", Turned(picture.Turn)) : string.Empty);
        return Pict(picture.Bytes, picture.Width, picture.Height, picture.Crop, settings.ToString());
    }

    private bool Pict(byte[] bytes, float width, float height, SKRect crop, string settings)
    {
        if (width <= 0 || height <= 0 || Store(bytes) is not { } stored)
        {
            return false;
        }

        // What is cut off is given at the size of the whole picture.
        var (wide, high) = (width / Math.Max(0.01f, 1 - crop.Left - crop.Right), height / Math.Max(0.01f, 1 - crop.Top - crop.Bottom));
        _out.Append("{\\pict").Append(settings.Length > 0 ? $"{{\\*\\picprop{settings}}}" : string.Empty);
        if (crop != default)
        {
            _out.Append(CultureInfo.InvariantCulture, $"\\piccropl{Far(wide * crop.Left)}\\piccropt{Far(high * crop.Top)}\\piccropr{Far(wide * crop.Right)}\\piccropb{Far(high * crop.Bottom)}");
        }

        _out.Append(CultureInfo.InvariantCulture, $"\\picw{Math.Max(1, Far(wide * 127 / 72))}\\pich{Math.Max(1, Far(high * 127 / 72))}\\picwgoal{Math.Max(1, Far(wide))}\\pichgoal{Math.Max(1, Far(high))}");
        _out.Append(stored.Extension switch { ".jpg" => "\\jpegblip", ".emf" => "\\emfblip", ".wmf" => "\\wmetafile8", _ => "\\pngblip" }).Append('\n');

        // Windows drawings stand here without the size that files of them begin with.
        _pictures.Add((_out.Length, stored.Bytes, stored.Extension == ".wmf" && stored.Bytes.Length > 22 ? 22 : 0));
        _out.Append('}');
        return true;

        static int Far(float points) => (int)Math.Round(Math.Clamp(points, -32000, 32000) * 20);
    }

    private static FlowParts.Stored? Store(byte[] bytes)
    {
        var stored = FlowParts.Picture(bytes);
        if (stored is null or { Extension: ".png" or ".jpg" or ".emf" or ".wmf" })
        {
            return stored;
        }

        using var image = SKImage.FromEncodedData(stored.Bytes);
        using var data = image?.Encode(SKEncodedImageFormat.Png, 100);
        return data is null ? null : new FlowParts.Stored(data.ToArray(), ".png", "image/png");
    }

    private void Draw(FloatPiece piece, RtfWriterLooks.Style style, int depth)
    {
        if (depth >= MostDepth)
        {
            return;
        }

        if (piece.InLine && IsPhoto(piece) && piece.Shape is null)
        {
            Picture(piece.Picture! with { Width = piece.Width, Height = piece.Height, Turn = piece.Turn != 0 ? piece.Turn : piece.Picture.Turn });
            return;
        }

        var height = piece.Height;
        if (piece.Grows || height <= 0)
        {
            height = Math.Max(height, Strips().LayFloat(piece, piece.Width, 1).Size.Height);
        }

        if (piece.InLine && !HasText(piece))
        {
            // Shapes always stand at a place of their own here. In the text there can only be a picture of one.
            var line = (piece.Line?.Width ?? 0) / 2;
            var (wide, high) = (piece.Width + (2 * line), height + (2 * line));
            if (FlowParts.Paint(wide, high, (page, area) => Strips().LayFloat(piece, piece.Width, 1).Draw(page, SKRect.Create(line, line, piece.Width, height))) is { } painted)
            {
                Pict(painted, wide, high, default, string.Empty);
            }

            return;
        }

        if (piece.Picture is { } photo && IsPhoto(piece) && piece.Shape is null && Store(photo.Bytes) is null)
        {
            Lost(photo, style);
            return;
        }

        Shape(piece.InLine ? piece with { AcrossFrom = Reference.Column, DownFrom = Reference.Paragraph, X = 0, Y = 0, Across = null, Down = null, Wrap = Wrap.Above } : piece, height, null, depth);
    }

    private FlowStrips Strips() => new(new PageNumbers(1, 1, NumberKind.Decimal), 700, _ct) { LargerGap = _flow.LargerGap };

    private static bool HasText(FloatPiece piece) => piece.Blocks.Count > 0 || piece.Parts.Any(HasText);

    private static bool IsPhoto(FloatPiece piece) => piece.Shape is not null || (piece.Picture is not null && piece.Blocks.Count == 0 && piece.Preset is null && piece.Drawn is null && piece.Parts.Count == 0);

    /// <param name="group">What it is a part of, if anything.</param>
    private void Shape(FloatPiece piece, float height, FloatPiece? group, int depth)
    {
        var isGroup = piece.Parts.Count > 0;
        _out.Append(isGroup ? "{\\shpgrp{\\*\\shpinst" : "{\\shp{\\*\\shpinst");
        if (group is null)
        {
            Place(piece, height);
        }
        else
        {
            _out.Append(CultureInfo.InvariantCulture, $"\\shplid{1025 + ++_shapes}{Set("relLeft", Twips(piece.X))}{Set("relTop", Twips(piece.Y))}{Set("relRight", Twips(piece.X) + Twips(piece.Width))}{Set("relBottom", Twips(piece.Y) + Twips(height))}{Set("fRelFlipH", piece.FlipX ? 1 : 0)}{Set("fRelFlipV", piece.FlipY ? 1 : 0)}");
        }

        if (group is null)
        {
            _out.Append(Set("fFlipH", piece.FlipX ? 1 : 0)).Append(Set("fFlipV", piece.FlipY ? 1 : 0));
        }

        _out.Append(piece.Turn % 360 != 0 ? Set(group is null ? "rotation" : "relRotation", Turned(piece.Turn)) : string.Empty);
        if (isGroup)
        {
            _out.Append(Set("groupLeft", 0)).Append(Set("groupTop", 0)).Append(Set("groupRight", Math.Max(1, Twips(piece.Width)))).Append(Set("groupBottom", Math.Max(1, Twips(height))));
            foreach (var part in piece.Parts)
            {
                if (depth < MostDepth)
                {
                    Shape(part, part.Height, piece, depth + 1);
                }
            }

            _out.Append("}}\n");
            return;
        }

        if (IsPhoto(piece))
        {
            // What only this app can draw becomes a picture.
            var bytes = piece.Shape is { } draw ? FlowParts.Paint(piece.Width, height, draw) : piece.Picture!.Bytes;
            _out.Append(Set("shapeType", 75));
            var crop = piece.Shape is null ? piece.Picture!.Crop : default;
            foreach (var (name, part) in new[] { ("cropFromLeft", crop.Left), ("cropFromTop", crop.Top), ("cropFromRight", crop.Right), ("cropFromBottom", crop.Bottom) })
            {
                _out.Append(part > 0 ? Set(name, (long)(part * 65536)) : string.Empty);
            }

            if (piece.Picture is { Alt.Length: > 0 } words)
            {
                _out.Append("{\\sp{\\sn wzDescription}{\\sv ").Append(RtfWriterLooks.Escape(words.Alt.Length > 1000 ? words.Alt[..1000] : words.Alt)).Append("}}");
            }

            Filling("pib", bytes, piece.Width, height);
        }
        else
        {
            Outline(piece, height);
            if (piece.Picture is { } picture)
            {
                _out.Append(Set("fillType", 3));
                Filling("fillBlip", picture.Bytes, piece.Width, height);
                _out.Append(Set("fFilled", 1));
            }
            else
            {
                _out.Append(Set("fFilled", piece.Fill is { Alpha: > 0 } ? 1 : 0));
                if (piece.Fill is { Alpha: > 0 } fill)
                {
                    _out.Append(Set("fillColor", Color(fill))).Append(fill.Alpha < 255 ? Set("fillOpacity", fill.Alpha * 65536 / 255) : string.Empty);
                }
            }
        }

        _out.Append(Set("fLine", piece.Line is { Width: > 0 } ? 1 : 0));
        if (piece.Line is { Width: > 0 } line)
        {
            _out.Append(Set("lineColor", Color(line.Color))).Append(Set("lineWidth", Emu(line.Width)));
            _out.Append(line.Kind switch { EdgeKind.Dotted => Set("lineDashing", 2), EdgeKind.Dashed => Set("lineDashing", 6), EdgeKind.Double => Set("lineStyle", 1), _ => string.Empty });
        }

        if (piece.Blocks.Count > 0)
        {
            var p = piece.Padding;
            _out.Append(Set("dxTextLeft", Emu(p.Left))).Append(Set("dyTextTop", Emu(p.Top))).Append(Set("dxTextRight", Emu(p.Right))).Append(Set("dyTextBottom", Emu(p.Bottom)));
            _out.Append(Set("anchorText", piece.TextAt switch { Side.Center => 1, Side.Right => 2, _ => 0 })).Append(Set("fFitShapeToText", piece.Grows ? 1 : 0)).Append(Set("WrapText", 0));
            _out.Append("{\\shptxt ");
            var before = _inBox;
            _inBox = true;
            Blocks(piece.Blocks[^1] is FlowTable ? [.. piece.Blocks, Small()] : piece.Blocks, "\\par", 0, depth + 1);
            _inBox = before;
            _out.Append('}');
        }

        _out.Append("}}\n");
    }

    private void Place(FloatPiece piece, float height)
    {
        var (x, y) = (piece.Across is null ? Twips(piece.X) : 0, piece.Down is null ? Twips(piece.Y) : 0);
        _out.Append(CultureInfo.InvariantCulture, $"\\shpleft{x}\\shptop{y}\\shpright{x + Twips(piece.Width)}\\shpbottom{y + Twips(height)}\\shpfhdr0");
        _out.Append(piece.AcrossFrom switch { Reference.Page => "\\shpbxpage", Reference.Margin => "\\shpbxmargin", _ => "\\shpbxcolumn" }).Append("\\shpbxignore");
        _out.Append(piece.DownFrom switch { Reference.Page => "\\shpbypage", Reference.Margin => "\\shpbymargin", _ => "\\shpbypara" }).Append("\\shpbyignore");
        _out.Append(piece.Wrap switch { Wrap.Above => "\\shpwr1", Wrap.Around => "\\shpwr2", _ => "\\shpwr3" });

        // LibreOffice takes the side that text goes around on for a wish to go around at all.
        _out.Append(piece.Wrap == Wrap.Around ? "\\shpwrk0" : string.Empty);
        _out.Append(CultureInfo.InvariantCulture, $"\\shpfblwtxt{(piece.Behind ? 1 : 0)}\\shpz{_shapes}\\shplid{1025 + ++_shapes}");
        _out.Append(Set("posrelh", piece.AcrossFrom switch { Reference.Page => 1, Reference.Margin => 0, _ => 2 })).Append(Set("posrelv", piece.DownFrom switch { Reference.Page => 1, Reference.Margin => 0, _ => 2 }));
        _out.Append(piece.Across is { } across ? Set("posh", across switch { Side.Center => 2, Side.Right => 3, _ => 1 }) : string.Empty);
        _out.Append(piece.Down is { } down ? Set("posv", down switch { Side.Center => 2, Side.Right => 3, _ => 1 }) : string.Empty);
        var away = piece.Away;
        _out.Append(Set("dxWrapDistLeft", Math.Max(0, Emu(away.Left)))).Append(Set("dyWrapDistTop", Math.Max(0, Emu(away.Top)))).Append(Set("dxWrapDistRight", Math.Max(0, Emu(away.Right)))).Append(Set("dyWrapDistBottom", Math.Max(0, Emu(away.Bottom))));
        _out.Append(piece.Behind ? Set("fBehindDocument", 1) : string.Empty).Append(Set("fLayoutInCell", 1));
    }

    private void Filling(string name, byte[]? bytes, float width, float height)
    {
        var before = _out.Length;
        _out.Append("{\\sp{\\sn ").Append(name).Append("}{\\sv ");
        if (bytes is null || !Pict(bytes, width, height, default, string.Empty))
        {
            _out.Length = before;
            return;
        }

        _out.Append("}}");
    }

    /// <summary>One of the ready-made forms that old files know, or else all of its points.</summary>
    private void Outline(FloatPiece piece, float height)
    {
        if (piece.Drawn is null && piece.Preset is null or "rect")
        {
            _out.Append(Set("shapeType", piece.Blocks.Count > 0 ? 202 : 1));
            return;
        }

        if (piece.Drawn is null && piece.Adjust is null or { Count: 0 } && ArtForms.Number(piece.Preset!) is { } number)
        {
            _out.Append(Set("shapeType", number));
            return;
        }

        const float fine = 100;
        var form = Form.Of(piece.Drawn is { } drawn ? drawn : new PresetOutline(piece.Preset!, piece.Adjust), piece.Width, height);
        var (points, steps) = (new List<SKPoint>(), new List<int>());
        foreach (var path in form.Paths)
        {
            var from = steps.Count;
            foreach (var step in path.Steps.Take(20_000))
            {
                switch (step.Kind)
                {
                    case StepKind.Move:
                        steps.Add(0x4000);
                        points.Add(step.A);
                        break;
                    case StepKind.Line:
                        steps.Add(0x0001);
                        points.Add(step.A);
                        break;
                    case StepKind.Curve:
                        steps.Add(0x2001);
                        points.AddRange([step.A, step.B, step.C]);
                        break;
                    default:
                        steps.Add(0x6001);
                        break;
                }
            }

            if (steps.Count > from)
            {
                steps.AddRange(path.Filled ? [] : [0xAA00]);
                steps.AddRange(path.Stroked ? [] : [0xAB00]);
                steps.Add(0x8000);
            }

            if (points.Count > 60_000)
            {
                break;
            }
        }

        string Whole(float value) => ((int)Math.Clamp(value * fine, -1e8f, 1e8f)).ToString(CultureInfo.InvariantCulture);
        _out.Append(Set("shapeType", 0)).Append(Set("geoLeft", 0)).Append(Set("geoTop", 0)).Append(Set("geoRight", Math.Max(1, (long)(piece.Width * fine)))).Append(Set("geoBottom", Math.Max(1, (long)(height * fine)))).Append(Set("shapePath", 4));
        _out.Append(CultureInfo.InvariantCulture, $"{{\\sp{{\\sn pVerticies}}{{\\sv 8;{points.Count};");
        _out.AppendJoin(';', points.Select(p => $"({Whole(p.X)},{Whole(p.Y)})"));
        _out.Append(CultureInfo.InvariantCulture, $"}}}}{{\\sp{{\\sn pSegmentInfo}}{{\\sv 2;{steps.Count};").AppendJoin(';', steps).Append("}}");
    }
}
