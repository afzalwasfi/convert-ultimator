using System.Globalization;
using System.Text;
using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Words;

// Pictures, shapes, boxes and groups.
internal sealed partial class DocxFlowWriter
{
    private static long Emu(float points) => (long)(Math.Clamp(points, -20_000, 20_000) * 12700);

    private static long Size(float points) => Math.Max(0, Emu(points));

    private void Draw(FloatPiece piece, int depth)
    {
        if (depth > MostDepth)
        {
            return;
        }

        var outside = _part;
        var before = Out.Length;
        var (kind, body) = Body(piece, depth);
        if (body.Length == 0)
        {
            Out.Length = before;
            if (piece.Picture is { Alt.Length: > 0 } lost)
            {
                // A picture that is not in the file: its description takes its place.
                Out.Append("<w:r><w:t>").Append(Escape("[" + lost.Alt + "]")).Append("</w:t></w:r>");
            }

            return;
        }

        var height = piece.Height;
        if (piece.Grows && piece.Blocks.Count > 0)
        {
            var strips = new FlowStrips(new PageNumbers(1, 1, NumberKind.Decimal), 700, _ct) { LargerGap = _flow.LargerGap };
            height = Math.Max(height, strips.LayFloat(piece, piece.Width, 1).Size.Height);
        }

        var id = (++_drawings).ToString(CultureInfo.InvariantCulture);
        var alt = piece.Picture?.Alt is { Length: > 0 } words ? $" descr=\"{Escape(words.Length > 1000 ? words[..1000] : words)}\"" : string.Empty;
        var drawing = new StringBuilder("<w:drawing>");
        if (piece.InLine)
        {
            drawing.Append("<wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\">");
        }
        else
        {
            drawing.Append(CultureInfo.InvariantCulture, $"<wp:anchor distT=\"{Size(piece.Away.Top)}\" distB=\"{Size(piece.Away.Bottom)}\" distL=\"{Size(piece.Away.Left)}\" distR=\"{Size(piece.Away.Right)}\" simplePos=\"0\" relativeHeight=\"{251658240 + _drawings}\" behindDoc=\"{(piece.Behind ? 1 : 0)}\" locked=\"0\" layoutInCell=\"1\" allowOverlap=\"1\"><wp:simplePos x=\"0\" y=\"0\"/>");
            drawing.Append($"<wp:positionH relativeFrom=\"{piece.AcrossFrom switch { Reference.Page => "page", Reference.Margin => "margin", _ => "column" }}\">");
            drawing.Append(piece.Across is { } side ? $"<wp:align>{side switch { Side.Center => "center", Side.Right => "right", _ => "left" }}</wp:align>" : $"<wp:posOffset>{Emu(piece.X)}</wp:posOffset>");
            drawing.Append($"</wp:positionH><wp:positionV relativeFrom=\"{piece.DownFrom switch { Reference.Page => "page", Reference.Margin => "margin", _ => "paragraph" }}\">");
            drawing.Append(piece.Down is { } down && piece.DownFrom is Reference.Page or Reference.Margin ? $"<wp:align>{down switch { Side.Center => "center", Side.Right => "bottom", _ => "top" }}</wp:align>" : $"<wp:posOffset>{Emu(piece.Y)}</wp:posOffset>");
            drawing.Append("</wp:positionV>");
        }

        drawing.Append(CultureInfo.InvariantCulture, $"<wp:extent cx=\"{Size(piece.Width)}\" cy=\"{Size(height)}\"/>");
        if (!piece.InLine)
        {
            drawing.Append(piece.Wrap switch { Wrap.Around => "<wp:wrapSquare wrapText=\"bothSides\"/>", Wrap.Above => "<wp:wrapTopAndBottom/>", _ => "<wp:wrapNone/>" });
        }

        drawing.Append(CultureInfo.InvariantCulture, $"<wp:docPr id=\"{id}\" name=\"Drawing {id}\"{alt}/><a:graphic><a:graphicData uri=\"{kind}\">").Append(body).Append("</a:graphicData></a:graphic>");
        drawing.Append(piece.InLine ? "</wp:inline></w:drawing>" : "</wp:anchor></w:drawing>");

        // Word before 2010 doesn't know shapes of this kind, and has to be told to leave them.
        var isPicture = kind.EndsWith("/picture", StringComparison.Ordinal);
        var needs = kind.EndsWith("Group", StringComparison.Ordinal) ? "wpg" : "wps";
        outside.Text.Append("<w:r>").Append(isPicture ? string.Empty : $"<mc:AlternateContent><mc:Choice Requires=\"{needs}\">").Append(drawing).Append(isPicture ? string.Empty : "</mc:Choice><mc:Fallback/></mc:AlternateContent>").Append("</w:r>");
    }

    private (string Kind, string Body) Body(FloatPiece piece, int depth)
    {
        const string shape = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
        const string photo = "http://schemas.openxmlformats.org/drawingml/2006/picture";
        if (piece.Parts.Count > 0)
        {
            var group = Group(piece, 0, 0, "wpg:wgp", depth);
            return ("http://schemas.microsoft.com/office/word/2010/wordprocessingGroup", group);
        }

        if (IsPhoto(piece))
        {
            return (photo, Photo(piece, 0, 0));
        }

        return (shape, Shape(piece, 0, 0, depth, false));
    }

    private static bool IsPhoto(FloatPiece piece) => piece.Shape is not null || (piece.Picture is not null && piece.Blocks.Count == 0 && piece.Preset is null && piece.Drawn is null);

    private string Group(FloatPiece piece, float x, float y, string element, int depth)
    {
        var text = new StringBuilder($"<{element}>");
        text.Append(element == "wpg:grpSp" ? $"<wpg:cNvPr id=\"{++_drawings}\" name=\"Group {_drawings}\"/>" : string.Empty).Append("<wpg:cNvGrpSpPr/>");
        text.Append(CultureInfo.InvariantCulture, $"<wpg:grpSpPr><a:xfrm{Turned(piece)}><a:off x=\"{Emu(x)}\" y=\"{Emu(y)}\"/><a:ext cx=\"{Size(piece.Width)}\" cy=\"{Size(piece.Height)}\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"{Size(piece.Width)}\" cy=\"{Size(piece.Height)}\"/></a:xfrm></wpg:grpSpPr>");
        foreach (var part in piece.Parts)
        {
            if (depth < MostDepth)
            {
                text.Append(part.Parts.Count > 0 ? Group(part, part.X, part.Y, "wpg:grpSp", depth + 1) : IsPhoto(part) ? Photo(part, part.X, part.Y) : Shape(part, part.X, part.Y, depth + 1, true));
            }
        }

        return text.Append($"</{element}>").ToString();
    }

    private static string Turned(FloatPiece piece)
    {
        var turn = (int)Math.Round((((piece.Turn % 360) + 360) % 360) * 60_000);
        return (turn == 0 ? string.Empty : $" rot=\"{turn}\"") + (piece.FlipX ? " flipH=\"1\"" : string.Empty) + (piece.FlipY ? " flipV=\"1\"" : string.Empty);
    }

    private static string Frame(FloatPiece piece, float x, float y) =>
        $"<a:xfrm{Turned(piece)}><a:off x=\"{Emu(x)}\" y=\"{Emu(y)}\"/><a:ext cx=\"{Size(piece.Width)}\" cy=\"{Size(piece.Height)}\"/></a:xfrm>";

    private string? Store(byte[] bytes)
    {
        if (FlowParts.Picture(bytes) is not { } stored)
        {
            return null;
        }

        if (!_media.TryGetValue(stored, out var name))
        {
            // Readers give the same picture out as different copies.
            var print = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stored.Bytes)) + stored.Extension;
            if (!_media2.TryGetValue(print, out name))
            {
                _media2[print] = name = $"media/image{_media2.Count + 1}{stored.Extension}";
            }

            _media[stored] = name;
        }

        return _part.Link("image", name);
    }

    private string Photo(FloatPiece piece, float x, float y)
    {
        // What only this app can draw becomes a picture.
        var bytes = piece.Shape is { } draw ? FlowParts.Paint(piece.Width, piece.Height, draw) : piece.Picture?.Bytes;
        if (bytes is null || Store(bytes) is not { } id)
        {
            return string.Empty;
        }

        var crop = piece.Shape is null ? piece.Picture!.Crop : default;
        int Cut(float part) => (int)(part * 100_000);
        var cut = crop == default ? string.Empty : $"<a:srcRect l=\"{Cut(crop.Left)}\" t=\"{Cut(crop.Top)}\" r=\"{Cut(crop.Right)}\" b=\"{Cut(crop.Bottom)}\"/>";
        var number = ++_drawings;
        return $"<pic:pic><pic:nvPicPr><pic:cNvPr id=\"{number}\" name=\"Picture {number}\"/><pic:cNvPicPr/></pic:nvPicPr><pic:blipFill><a:blip r:embed=\"{id}\"/>{cut}<a:stretch><a:fillRect/></a:stretch></pic:blipFill>"
            + $"<pic:spPr>{Frame(piece with { Turn = piece.Turn != 0 ? piece.Turn : piece.Picture?.Turn ?? 0 }, x, y)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom>{Pen(piece.Line)}</pic:spPr></pic:pic>";
    }

    private static string Color(SKColor color) => $"<a:srgbClr val=\"{color.Red:X2}{color.Green:X2}{color.Blue:X2}\">" + (color.Alpha < 255 ? $"<a:alpha val=\"{color.Alpha * 100_000 / 255}\"/>" : string.Empty) + "</a:srgbClr>";

    private static string Pen(Edge? line) => line is not { Width: > 0 } ? "<a:ln><a:noFill/></a:ln>"
        : $"<a:ln w=\"{Math.Clamp(Emu(line.Width), 1, 20_116_800)}\"{(line.Kind == EdgeKind.Double ? " cmpd=\"dbl\"" : string.Empty)}><a:solidFill>{Color(line.Color)}</a:solidFill>{line.Kind switch { EdgeKind.Dotted => "<a:prstDash val=\"sysDot\"/>", EdgeKind.Dashed => "<a:prstDash val=\"dash\"/>", _ => string.Empty }}</a:ln>";

    private string Shape(FloatPiece piece, float x, float y, int depth, bool inGroup)
    {
        var name = inGroup ? $"<wps:cNvPr id=\"{++_drawings}\" name=\"Shape {_drawings}\"/>" : string.Empty;
        var box = piece.Blocks.Count > 0;
        var text = new StringBuilder("<wps:wsp>").Append(name).Append(box ? "<wps:cNvSpPr txBox=\"1\"/>" : "<wps:cNvSpPr/>").Append("<wps:spPr>").Append(Frame(piece, x, y));
        if (piece.Drawn is { } drawn)
        {
            Path(text, drawn);
        }
        else
        {
            var preset = piece.Preset is { } known && PresetForms.Has(known) ? known : "rect";
            var adjust = string.Concat(piece.Adjust?.Select(a => $"<a:gd name=\"{Escape(a.Key)}\" fmla=\"val {(long)Math.Clamp(a.Value, int.MinValue, int.MaxValue)}\"/>") ?? []);
            text.Append($"<a:prstGeom prst=\"{preset}\"><a:avLst>{adjust}</a:avLst></a:prstGeom>");
        }

        text.Append(piece.Picture is { } picture && Store(picture.Bytes) is { } id ? $"<a:blipFill><a:blip r:embed=\"{id}\"/><a:stretch><a:fillRect/></a:stretch></a:blipFill>"
            : piece.Fill is { } fill ? $"<a:solidFill>{Color(fill)}</a:solidFill>" : "<a:noFill/>");
        text.Append(Pen(piece.Line)).Append("</wps:spPr>");
        if (box)
        {
            // The text goes through the same steps as the rest and is taken from there.
            var (from, before, room) = (Out.Length, _inBox, _room);
            (_inBox, _room) = (true, piece.Width - piece.Padding.Left - piece.Padding.Right);
            Blocks(piece.Blocks, null, depth + 1);
            _room = room;
            if (piece.Blocks[^1] is FlowTable)
            {
                Paragraph(Small(), null, depth + 1);
            }

            _inBox = before;
            var inside = Out.ToString(from, Out.Length - from);
            Out.Length = from;
            text.Append("<wps:txbx><w:txbxContent>").Append(inside).Append("</w:txbxContent></wps:txbx>");
        }

        var p = piece.Padding;
        text.Append(CultureInfo.InvariantCulture, $"<wps:bodyPr wrap=\"square\" lIns=\"{Size(p.Left)}\" tIns=\"{Size(p.Top)}\" rIns=\"{Size(p.Right)}\" bIns=\"{Size(p.Bottom)}\" anchor=\"{piece.TextAt switch { Side.Center => "ctr", Side.Right => "b", _ => "t" }}\">{(piece.Grows && box ? "<a:spAutoFit/>" : "<a:noAutofit/>")}</wps:bodyPr>");
        return text.Append("</wps:wsp>").ToString();
    }

    private static void Path(StringBuilder text, PathOutline outline)
    {
        text.Append("<a:custGeom><a:avLst/><a:gdLst/><a:ahLst/><a:cxnLst/><a:rect l=\"0\" t=\"0\" r=\"r\" b=\"b\"/><a:pathLst>");
        foreach (var path in outline.Paths)
        {
            // Points are whole numbers there, so small ones are written in finer units.
            var points = path.Steps.SelectMany(s => new[] { s.A, s.B, s.C });
            var (width, height) = (path.Width > 0 ? path.Width : Math.Max(0.001f, points.Max(p => p.X)), path.Height > 0 ? path.Height : Math.Max(0.001f, points.Max(p => p.Y)));
            float sx = 100_000 / width, sy = 100_000 / height;
            string Point(SKPoint p) => string.Create(CultureInfo.InvariantCulture, $"<a:pt x=\"{(long)Math.Clamp(p.X * sx, -1e8, 1e8)}\" y=\"{(long)Math.Clamp(p.Y * sy, -1e8, 1e8)}\"/>");
            text.Append(CultureInfo.InvariantCulture, $"<a:path w=\"100000\" h=\"100000\"{(path.Filled ? string.Empty : " fill=\"none\"")}{(path.Stroked ? string.Empty : " stroke=\"0\"")}>");
            foreach (var step in path.Steps)
            {
                text.Append(step.Kind switch
                {
                    StepKind.Move => $"<a:moveTo>{Point(step.A)}</a:moveTo>",
                    StepKind.Line => $"<a:lnTo>{Point(step.A)}</a:lnTo>",
                    StepKind.Curve => $"<a:cubicBezTo>{Point(step.A)}{Point(step.B)}{Point(step.C)}</a:cubicBezTo>",
                    _ => "<a:close/>",
                });
            }

            text.Append("</a:path>");
        }

        text.Append("</a:pathLst></a:custGeom>");
    }
}
