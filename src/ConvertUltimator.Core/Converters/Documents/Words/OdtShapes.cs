using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

// Pictures, boxes, shapes and groups.
internal sealed partial class OdtFlowWriter
{
    private void Draw(FloatPiece piece, int depth)
    {
        // Breaks belong to the paragraph around it, not to the first one inside.
        var before = (_break, _master);
        (_break, _master) = (string.Empty, string.Empty);
        Thing(piece, $" text:anchor-type=\"{(piece.InLine ? "as-char" : "paragraph")}\"", piece.InLine ? 0 : piece.X, piece.InLine ? 0 : piece.Y, depth, Around(piece));
        (_break, _master) = before;
    }

    /// <summary>How text goes around it, and where it stands.</summary>
    private static string Around(FloatPiece piece)
    {
        if (piece.InLine)
        {
            return " style:vertical-pos=\"top\" style:vertical-rel=\"baseline\"";
        }

        var text = new StringBuilder(piece.Wrap switch
        {
            Wrap.Around => " style:wrap=\"parallel\" style:number-wrapped-paragraphs=\"no-limit\"",
            Wrap.Above => " style:wrap=\"none\"",
            _ => $" style:wrap=\"run-through\" style:run-through=\"{(piece.Behind ? "background" : "foreground")}\"",
        });
        text.Append($" fo:margin-left=\"{Length(piece.Away.Left)}\" fo:margin-right=\"{Length(piece.Away.Right)}\" fo:margin-top=\"{Length(piece.Away.Top)}\" fo:margin-bottom=\"{Length(piece.Away.Bottom)}\"");
        text.Append($" style:horizontal-pos=\"{piece.Across switch { null => "from-left", Side.Center => "center", Side.Right => "right", _ => "left" }}\" style:horizontal-rel=\"{piece.AcrossFrom switch { Reference.Page => "page", Reference.Margin => "page-content", _ => "paragraph" }}\"");
        var fixedDown = piece.DownFrom is Reference.Page or Reference.Margin;
        text.Append($" style:vertical-pos=\"{(fixedDown ? piece.Down switch { null => "from-top", Side.Center => "middle", Side.Right => "bottom", _ => "top" } : "from-top")}\" style:vertical-rel=\"{piece.DownFrom switch { Reference.Page => "page", Reference.Margin => "page-content", _ => "paragraph" }}\"");
        return text.ToString();
    }

    private void Thing(FloatPiece piece, string anchor, float x, float y, int depth, string around)
    {
        if (depth > MostDepth)
        {
            return;
        }

        var number = (++_drawings).ToString(CultureInfo.InvariantCulture);
        if (piece.Parts.Count > 0)
        {
            var group = _looks.Pool.Name("Shape", "graphic", null, string.Empty, $"<style:graphic-properties{around}/>");
            _out.Append($"<draw:g{anchor} draw:z-index=\"{number}\" draw:style-name=\"{group}\">");
            foreach (var part in piece.Parts)
            {
                Thing(part, string.Empty, x + part.X, y + part.Y, depth + 1, string.Empty);
            }

            _out.Append("</draw:g>");
            return;
        }

        var bytes = piece.Shape is { } draw ? FlowParts.Paint(piece.Width, piece.Height, draw) : piece.Picture?.Bytes;
        var stored = bytes is null ? null : FlowParts.Picture(bytes);
        var isForm = piece.Shape is null && (piece.Preset is not null || piece.Drawn is not null);
        if (stored is null && !isForm && piece.Blocks.Count == 0 && piece.Picture is not null)
        {
            // A picture that is not in the file: its description takes its place.
            if (piece.Picture.Alt.Length > 0 && anchor.Length > 0)
            {
                _out.Append(Escape("[" + piece.Picture.Alt + "]"));
            }

            return;
        }

        var place = Place(piece, x, y);
        var fill = piece.Fill is { } color
            ? $" draw:fill=\"solid\" draw:fill-color=\"#{color.Red:x2}{color.Green:x2}{color.Blue:x2}\"" + (color.Alpha < 255 ? $" draw:opacity=\"{color.Alpha * 100 / 255}%\"" : string.Empty)
            : " draw:fill=\"none\"";
        var alt = piece.Picture?.Alt is { Length: > 0 } words ? $"<svg:desc>{Escape(words)}</svg:desc>" : string.Empty;
        if (stored is not null && !isForm && piece.Blocks.Count == 0)
        {
            var crop = piece.Shape is null ? piece.Picture!.Crop : default;
            var look = _looks.Pool.Name("Shape", "graphic", null, string.Empty, $"<style:graphic-properties{around}{fill}{Stroke(piece.Line)}{Border(piece.Line)} fo:padding=\"0pt\"{Clip(crop, stored)}/>");
            _out.Append($"<draw:frame{anchor} draw:z-index=\"{number}\" draw:style-name=\"{look}\" draw:name=\"Picture{number}\"{place}><draw:image xlink:href=\"{Store(stored)}\" xlink:type=\"simple\" xlink:show=\"embed\" xlink:actuate=\"onLoad\"/>{alt}</draw:frame>");
            return;
        }

        var p = piece.Padding;
        var padding = $" fo:padding-top=\"{Length(p.Top)}\" fo:padding-bottom=\"{Length(p.Bottom)}\" fo:padding-left=\"{Length(p.Left)}\" fo:padding-right=\"{Length(p.Right)}\"";
        var at = piece.TextAt switch { Side.Center => "middle", Side.Right => "bottom", _ => "top" };
        if (!isForm && anchor.Length > 0 && piece.Blocks.Count > 0)
        {
            var back = piece.Fill is { } shade ? $" fo:background-color=\"#{shade.Red:x2}{shade.Green:x2}{shade.Blue:x2}\"" : " fo:background-color=\"transparent\"";
            var look = _looks.Pool.Name("Shape", "graphic", null, string.Empty, $"<style:graphic-properties{around}{fill}{back}{Stroke(piece.Line)}{Border(piece.Line)}{padding} draw:textarea-vertical-align=\"{at}\"/>");
            if (piece.Grows)
            {
                place = place.Replace($" svg:height=\"{Length(piece.Height)}\"", string.Empty, StringComparison.Ordinal);
            }

            _out.Append($"<draw:frame{anchor} draw:z-index=\"{number}\" draw:style-name=\"{look}\" draw:name=\"Box{number}\"{place}><draw:text-box{(piece.Grows ? $" fo:min-height=\"{Length(Math.Max(1, piece.Height))}\"" : string.Empty)}>");
            var room = _room;
            _room = piece.Width - p.Left - p.Right;
            Blocks(piece.Blocks, depth + 1);
            _room = room;
            _out.Append("</draw:text-box></draw:frame>");
            return;
        }

        var stroke = Stroke(piece.Line);
        var shape = _looks.Pool.Name("Shape", "graphic", null, string.Empty, $"<style:graphic-properties{around}{fill}{stroke}{padding} draw:textarea-vertical-align=\"{at}\" draw:textarea-horizontal-align=\"justify\" draw:auto-grow-height=\"false\" draw:auto-grow-width=\"false\" fo:wrap-option=\"wrap\"/>");
        if (piece.Preset is "line" or "straightConnector1" && piece.Turn % 360 == 0)
        {
            var (x1, x2) = piece.FlipX ? (x + piece.Width, x) : (x, x + piece.Width);
            var (y1, y2) = piece.FlipY ? (y + piece.Height, y) : (y, y + piece.Height);
            _out.Append($"<draw:line{anchor} draw:z-index=\"{number}\" draw:style-name=\"{shape}\" svg:x1=\"{Length(x1)}\" svg:y1=\"{Length(y1)}\" svg:x2=\"{Length(x2)}\" svg:y2=\"{Length(y2)}\"><text:p/></draw:line>");
            return;
        }

        _out.Append($"<draw:custom-shape{anchor} draw:z-index=\"{number}\" draw:style-name=\"{shape}\"{place}>");

        // Only plain paragraphs can stand in a shape.
        var inside = FlowParts.Paragraphs(piece.Blocks, 0).ToList();
        if (inside.Count > 0)
        {
            Blocks(inside, depth + 1);
        }

        _out.Append(Geometry(piece)).Append("</draw:custom-shape>");
    }

    /// <summary>Position and size. Turned things are moved after they were turned about their corner.</summary>
    private static string Place(FloatPiece piece, float x, float y)
    {
        var size = $" svg:width=\"{Length(Math.Max(0.1f, piece.Width))}\" svg:height=\"{Length(Math.Max(0.1f, piece.Height))}\"";
        var turn = piece.Turn != 0 ? piece.Turn : piece.Picture?.Turn ?? 0;
        if (turn % 360 == 0)
        {
            return $"{size} svg:x=\"{Length(x)}\" svg:y=\"{Length(y)}\"";
        }

        var angle = turn * MathF.PI / 180;
        var (halfWidth, halfHeight) = (piece.Width / 2, piece.Height / 2);
        var middle = new SKPoint((halfWidth * MathF.Cos(angle)) - (halfHeight * MathF.Sin(angle)), (halfWidth * MathF.Sin(angle)) + (halfHeight * MathF.Cos(angle)));
        return size + string.Create(CultureInfo.InvariantCulture, $" draw:transform=\"rotate ({-angle:0.######}) translate ({Length(x + halfWidth - middle.X)} {Length(y + halfHeight - middle.Y)})\"");
    }

    /// <summary>Frames need it too: without it LibreOffice draws a blue line of its own around them, whatever their border is.</summary>
    private static string Stroke(Edge? line) => line is not { Width: > 0 } ? " draw:stroke=\"none\"" : $" draw:stroke=\"{(line.Kind is EdgeKind.Dashed or EdgeKind.Dotted ? "dash" : "solid")}\" svg:stroke-width=\"{Length(line.Width)}\" svg:stroke-color=\"#{line.Color.Red:x2}{line.Color.Green:x2}{line.Color.Blue:x2}\"";

    private static string Border(Edge? line) => line is not { Width: > 0 } ? " fo:border=\"none\"" : $" fo:border=\"{Length(line.Width)} {line.Kind switch { EdgeKind.Dotted => "dotted", EdgeKind.Dashed => "dashed", EdgeKind.Double => "double", _ => "solid" }} #{line.Color.Red:x2}{line.Color.Green:x2}{line.Color.Blue:x2}\"";

    private static string Clip(SKRect crop, FlowParts.Stored stored)
    {
        if (crop == default || OdtFlowReader.SizeOf(stored.Bytes) is not { } size)
        {
            return string.Empty;
        }

        return $" fo:clip=\"rect({Length(crop.Top * size.Height)}, {Length(crop.Right * size.Width)}, {Length(crop.Bottom * size.Height)}, {Length(crop.Left * size.Width)})\"";
    }

    private string Store(FlowParts.Stored stored)
    {
        if (!_media.TryGetValue(stored, out var name))
        {
            var print = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stored.Bytes))[..32];
            if (!_files.TryGetValue(print, out var known))
            {
                _files[print] = known = ($"Pictures/{print}{stored.Extension}", stored);
            }

            _media[stored] = name = known.Name;
        }

        return name;
    }

    /// <summary>The form with all its points, so that any program can draw it, and its name for those that know it.</summary>
    private static string Geometry(FloatPiece piece)
    {
        const float fine = 100;
        var outline = (Outline?)piece.Drawn ?? (piece.Preset is { } preset && PresetForms.Has(preset) ? new PresetOutline(preset, piece.Adjust) : Outline.Box);
        var form = Form.Of(outline, piece.Width, piece.Height);
        var text = new StringBuilder();
        foreach (var path in form.Paths.Take(50))
        {
            foreach (var step in path.Steps)
            {
                string Point(SKPoint p) => string.Create(CultureInfo.InvariantCulture, $" {(long)(p.X * fine)} {(long)(p.Y * fine)}");
                text.Append(step.Kind switch { StepKind.Move => "M" + Point(step.A), StepKind.Line => "L" + Point(step.A), StepKind.Curve => "C" + Point(step.A) + Point(step.B) + Point(step.C), _ => "Z" }).Append(' ');
            }

            text.Append(path.Filled ? string.Empty : "F ").Append(path.Stroked ? string.Empty : "S ").Append("N ");
        }

        var type = outline is PresetOutline named ? "ooxml-" + named.Name : "non-primitive";
        var values = outline is PresetOutline { Adjust: { Count: > 0 } adjust } own ? " draw:modifiers=\"" + string.Join(' ', PresetForms.Usual(own.Name).Select(u => ((long)Math.Clamp(adjust.GetValueOrDefault(u.Name, u.Value), int.MinValue, int.MaxValue)).ToString(CultureInfo.InvariantCulture))) + "\"" : string.Empty;
        var mirror = (piece.FlipX ? " draw:mirror-horizontal=\"true\"" : string.Empty) + (piece.FlipY ? " draw:mirror-vertical=\"true\"" : string.Empty);
        return $"<draw:enhanced-geometry svg:viewBox=\"0 0 {Math.Max(1, (long)(piece.Width * fine))} {Math.Max(1, (long)(piece.Height * fine))}\" draw:type=\"{type}\"{values}{mirror} draw:enhanced-path=\"{text.ToString().TrimEnd()}\"/>";
    }
}
