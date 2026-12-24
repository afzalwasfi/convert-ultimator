using ConvertUltimator.Core.Converters.Documents.Layout;
using ConvertUltimator.Core.Converters.Documents.Layout.Shapes;
using SkiaSharp;

namespace ConvertUltimator.Core.Converters.Documents.Old.Art;

/// <summary>
/// The forms of old shapes. The ready-made ones have a number, and yellow handles that count in a box of 21600 by 21600,
/// while newer files give the same forms a name and count in parts of the shape's shorter side.
/// </summary>
internal static class ArtForms
{
    private const float Box = 21600;
    private const int MostPoints = 500_000;

    /// <summary>Turns the handles of a shape into the newer numbers, given its width and height as parts of the shorter side.</summary>
    private delegate double[] Convert(double[] a, double w, double h);

    private sealed record Form(string Name, double[]? Usual = null, Convert? Newer = null, bool UpsideDown = false);

    private static readonly Dictionary<int, Form> Forms = Make();

    private static double Part(double value) => value * 100000 / Box;

    private static Dictionary<int, Form> Make()
    {
        Convert same = (a, _, _) => [.. a.Select(Part)];
        Convert across = (a, w, _) => [Part(a[0]) * w];
        Convert fromRight = (a, w, _) => [Part(Box - a[0]) * w];
        Convert down = (a, _, h) => [Part(a[0]) * h];
        Convert tail = (a, _, _) => [Part(a[0] - 10800), Part(a[1] - 10800)];
        Convert star = (a, _, _) => [50000 - Part(a[0])];
        Convert right = (a, w, _) => [Part(10800 - a[1]) * 2, Part(Box - a[0]) * w];
        Convert callout = (a, _, _) => [.. a.Reverse().Select(Part)];
        Convert brace = (a, _, h) => [Part(a[0]) * h, Part(a[1])];
        double[] twoPoints = [-8280, 24300, -1800, 4050], threePoints = [-10080, 24300, -3600, 4050, -1800, 4050], fourPoints = [23400, 24400, 25200, 21600, 25200, 4050, 23400, 4050];
        var forms = new Dictionary<int, Form>
        {
            [2] = new("roundRect", [3600], same),
            [5] = new("triangle", [10800], same),
            [7] = new("parallelogram", [5400], across),
            [8] = new("trapezoid", [5400], across, UpsideDown: true),
            [9] = new("hexagon", [5400], across),
            [10] = new("octagon", [6326], same),
            [11] = new("plus", [5400], same),
            [13] = new("rightArrow", [16200, 5400], right),
            [14] = new("rightArrow", [16200, 5400], right),
            [15] = new("homePlate", [16200], fromRight),
            [16] = new("cube", [5400], same),
            [21] = new("plaque", [3600], same),
            [22] = new("can", [5400], down),
            [23] = new("donut", [5400], same),
            [34] = new("bentConnector3", [10800], same),
            [35] = new("bentConnector4", [10800, 10800], same),
            [36] = new("bentConnector5", [10800, 10800, 10800], same),
            [38] = new("curvedConnector3", [10800], same),
            [39] = new("curvedConnector4", [10800, 10800], same),
            [40] = new("curvedConnector5", [10800, 10800, 10800], same),
            [53] = new("ribbon", [5400, 2700], (a, _, _) => [Part(a[1]), Part(10800 - a[0]) * 2]),
            [54] = new("ribbon2", [5400, 18900], (a, _, _) => [Part(Box - a[1]), Part(10800 - a[0]) * 2]),
            [55] = new("chevron", [16200], fromRight),
            [57] = new("noSmoking", [2700], same),
            [58] = new("star8", [2538], star),
            [59] = new("star16", [2700], star),
            [60] = new("star32", [2700], star),
            [92] = new("star24", [2700], star),
            [187] = new("star4", [8100], star),
            [61] = new("wedgeRectCallout", [1400, 25920], tail),
            [62] = new("wedgeRoundRectCallout", [1400, 25920], tail),
            [63] = new("wedgeEllipseCallout", [1400, 25920], tail),
            [106] = new("cloudCallout", [1400, 25920], tail),
            [64] = new("wave", [2809, 10800], (a, _, _) => [Part(a[0]), Part(a[1] - 10800)]),
            [188] = new("doubleWave", [1404, 10800], (a, _, _) => [Part(a[0]), Part(a[1] - 10800)]),
            [65] = new("foldedCorner", [18900], (a, _, _) => [Part(Box - a[0])]),
            [66] = new("leftArrow", [5400, 5400], (a, w, _) => [Part(10800 - a[1]) * 2, Part(a[0]) * w]),
            [67] = new("downArrow", [16200, 5400], (a, _, h) => [Part(10800 - a[1]) * 2, Part(Box - a[0]) * h]),
            [68] = new("upArrow", [5400, 5400], (a, _, h) => [Part(10800 - a[1]) * 2, Part(a[0]) * h]),
            [69] = new("leftRightArrow", [4320, 5400], (a, w, _) => [Part(10800 - a[1]) * 2, Part(a[0]) * w]),
            [70] = new("upDownArrow", [5400, 4320], (a, _, h) => [Part(10800 - a[0]) * 2, Part(a[1]) * h]),
            [76] = new("quadArrow", [6480, 8640, 4320], (a, _, _) => [Part(10800 - a[1]) * 2, Part(10800 - a[0]), Part(a[2])]),
            [77] = new("leftArrowCallout", [7200, 5400, 3600, 8100], (a, w, h) => [Part(10800 - a[3]) * 2 * h, Part(10800 - a[1]) * h, Part(a[2]) * w, Part(Box - a[0])]),
            [78] = new("rightArrowCallout", [14400, 5400, 18000, 8100], (a, w, h) => [Part(10800 - a[3]) * 2 * h, Part(10800 - a[1]) * h, Part(Box - a[2]) * w, Part(a[0])]),
            [79] = new("upArrowCallout", [7200, 5400, 3600, 8100], (a, w, h) => [Part(10800 - a[3]) * 2 * w, Part(10800 - a[1]) * w, Part(a[2]) * h, Part(Box - a[0])]),
            [80] = new("downArrowCallout", [14400, 5400, 18000, 8100], (a, w, h) => [Part(10800 - a[3]) * 2 * w, Part(10800 - a[1]) * w, Part(Box - a[2]) * h, Part(a[0])]),
            [84] = new("bevel", [2700], same),
            [85] = new("leftBracket", [1800], down),
            [86] = new("rightBracket", [1800], down),
            [87] = new("leftBrace", [1800, 10800], brace),
            [88] = new("rightBrace", [1800, 10800], brace),
            [93] = new("stripedRightArrow", [16200, 5400], right),
            [94] = new("notchedRightArrow", [16200, 5400], right),
            [95] = new("blockArc", [11796480, 5400], (a, _, _) => [Around(a[0] / 65536), Around(180 - (a[0] / 65536)), Part(10800 - a[1])]),
            [96] = new("smileyFace", [17520], (a, _, _) => [Part(a[0] - 16515)]),
            [97] = new("verticalScroll", [2700], same),
            [98] = new("horizontalScroll", [2700], same),
            [183] = new("sun", [5400], same),
            [184] = new("moon", [10800], same),
            [185] = new("bracketPair", [3600], same),
            [186] = new("bracePair", [1800], same),
        };
        foreach (var (first, name) in new[] { (41, "callout"), (44, "accentCallout"), (47, "borderCallout"), (50, "accentBorderCallout") })
        {
            forms[first] = new(name + "1", twoPoints, callout);
            forms[first + 1] = new(name + "2", threePoints, callout);
            forms[first + 2] = new(name + "3", fourPoints, callout);
        }

        foreach (var (number, name) in new (int, string)[]
        {
            (1, "rect"), (3, "ellipse"), (4, "diamond"), (6, "rtTriangle"), (12, "star5"), (17, "wedgeRoundRectCallout"), (18, "star16"), (20, "line"), (32, "straightConnector1"), (33, "bentConnector2"), (37, "curvedConnector2"),
            (56, "pentagon"), (71, "irregularSeal1"), (72, "irregularSeal2"), (73, "lightningBolt"), (74, "heart"), (81, "leftRightArrowCallout"), (82, "upDownArrowCallout"), (83, "quadArrowCallout"),
            (89, "leftUpArrow"), (90, "bentUpArrow"), (91, "bentArrow"), (99, "circularArrow"), (101, "uturnArrow"), (102, "curvedRightArrow"), (103, "curvedLeftArrow"), (104, "curvedUpArrow"), (105, "curvedDownArrow"),
            (107, "ellipseRibbon"), (108, "ellipseRibbon2"), (109, "flowChartProcess"), (110, "flowChartDecision"), (111, "flowChartInputOutput"), (112, "flowChartPredefinedProcess"), (113, "flowChartInternalStorage"),
            (114, "flowChartDocument"), (115, "flowChartMultidocument"), (116, "flowChartTerminator"), (117, "flowChartPreparation"), (118, "flowChartManualInput"), (119, "flowChartManualOperation"),
            (120, "flowChartConnector"), (121, "flowChartPunchedCard"), (122, "flowChartPunchedTape"), (123, "flowChartSummingJunction"), (124, "flowChartOr"), (125, "flowChartCollate"), (126, "flowChartSort"),
            (127, "flowChartExtract"), (128, "flowChartMerge"), (129, "flowChartOfflineStorage"), (130, "flowChartOnlineStorage"), (131, "flowChartMagneticTape"), (132, "flowChartMagneticDisk"), (133, "flowChartMagneticDrum"),
            (134, "flowChartDisplay"), (135, "flowChartDelay"), (176, "flowChartAlternateProcess"), (177, "flowChartOffpageConnector"), (182, "leftRightUpArrow"), (189, "actionButtonBlank"), (190, "actionButtonHome"),
            (191, "actionButtonHelp"), (192, "actionButtonInformation"), (193, "actionButtonForwardNext"), (194, "actionButtonBackPrevious"), (195, "actionButtonEnd"), (196, "actionButtonBeginning"),
            (197, "actionButtonReturn"), (198, "actionButtonDocument"), (199, "actionButtonSound"), (200, "actionButtonMovie"),
        })
        {
            forms[number] = new(name);
        }

        return forms;
    }

    private static double Around(double degrees) => ((degrees % 360) + 360) % 360 * 60000;

    /// <summary>The number of a form by its newer name, if it looks the same without any handles moved.</summary>
    public static int? Number(string name) => Forms.Where(f => f.Value.Name == name && !f.Value.UpsideDown).Select(f => (int?)f.Key).FirstOrDefault();

    public static string? Name(int type) => Forms.GetValueOrDefault(type)?.Name;

    /// <summary>Lines have no inside to fill.</summary>
    public static bool IsLine(int type) => type is 19 or 20 or (>= 32 and <= 40);

    public static Outline Of(ArtShape shape, float width, float height)
    {
        if (shape.Type is 0 or 100 && shape.Settings.Has(0x145) && Drawn(shape.Settings) is { } drawn)
        {
            return drawn;
        }

        if (shape.Type == 19)
        {
            return Arc(shape.Settings);
        }

        if (!Forms.TryGetValue(shape.Type, out var form) || !PresetForms.Has(form.Name))
        {
            return Outline.Box;
        }

        Dictionary<string, double>? handles = null;
        if (form is { Usual: { } usual, Newer: { } newer })
        {
            var own = usual.Select((u, i) => (double)shape.Settings.Get(0x147 + i, (int)u)).ToArray();
            if (!own.SequenceEqual(usual))
            {
                var less = Math.Max(0.01, Math.Min(width, height));
                var values = newer(own, Math.Max(width, 0.01) / less, Math.Max(height, 0.01) / less);
                handles = [];
                for (var i = 0; i < values.Length; i++)
                {
                    handles[values.Length == 1 ? "adj" : "adj" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)] = values[i];
                }

                if (form.Name.StartsWith("bentConnector", StringComparison.Ordinal) || form.Name.StartsWith("curvedConnector", StringComparison.Ordinal))
                {
                    handles = values.Select((v, i) => (v, i)).ToDictionary(v => "adj" + (v.i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), v => v.v);
                }
            }
        }

        return form.UpsideDown ? Turned(handles, width, height) : new PresetOutline(form.Name, handles);
    }

    /// <summary>Old trapezoids are wide at the top, new ones at the bottom.</summary>
    private static PathOutline Turned(Dictionary<string, double>? handles, float width, float height)
    {
        var less = Math.Max(0.01f, Math.Min(width, height));
        var side = Math.Clamp((float)(handles?["adj"] ?? 25000 * width / less) * less / 100000 / Math.Max(0.01f, width), 0, 0.5f);
        return new PathOutline([new OutlinePath([Step.Move(0, 0), Step.Line(1, 0), Step.Line(1 - side, 1), Step.Line(side, 1), Step.Close()], 1, 1)])
        {
            TextArea = new SKRect((side / 2) + 0.08f, 0.08f, 1 - (side / 2) - 0.08f, 0.92f),
        };
    }

    /// <summary>The box of an old arc is not that of its whole ellipse, so it has to be drawn by hand.</summary>
    private static PathOutline Arc(ArtSettings own)
    {
        float from = own.Fixed(0x147, -90), to = own.Fixed(0x148, 0);
        var box = Area(own);
        var sweep = (((to - from) % 360) + 360) % 360;
        var points = Paths.Make(p => p.AddArc(new SKRect(-Box, 0, Box, 2 * Box), from, sweep), SKMatrix.CreateTranslation(-box.Left, -box.Top));
        using (points)
        {
            var line = Steps(points);
            return new PathOutline([
                new OutlinePath([.. line, Step.Line(-box.Left, Box - box.Top), Step.Close()], box.Width, box.Height) { Stroked = false },
                new OutlinePath(line, box.Width, box.Height) { Filled = false },
            ]);
        }
    }

    public static List<Step> Steps(SKPath path)
    {
        var steps = new List<Step>();
        using var each = path.CreateRawIterator();
        var p = new SKPoint[4];
        for (var verb = each.Next(p); verb != SKPathVerb.Done && steps.Count < MostPoints; verb = each.Next(p))
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    steps.Add(new Step(StepKind.Move, p[0]));
                    break;
                case SKPathVerb.Line:
                    steps.Add(new Step(StepKind.Line, p[1]));
                    break;
                case SKPathVerb.Quad:
                    steps.Add(Quad(p[0], p[1], p[2]));
                    break;
                case SKPathVerb.Conic:
                    foreach (var part in SKPath.ConvertConicToQuads(p[0], p[1], p[2], each.ConicWeight(), 2).Skip(1).Chunk(2).Where(c => c.Length == 2))
                    {
                        steps.Add(Quad(p[0], part[0], part[1]));
                        p[0] = part[1];
                    }

                    break;
                case SKPathVerb.Cubic:
                    steps.Add(Step.Curve(p[1], p[2], p[3]));
                    break;
                case SKPathVerb.Close:
                    steps.Add(Step.Close());
                    break;
            }
        }

        return steps;
    }

    private static Step Quad(SKPoint from, SKPoint by, SKPoint to) =>
        Step.Curve(new SKPoint(from.X + ((by.X - from.X) * 2 / 3), from.Y + ((by.Y - from.Y) * 2 / 3)), new SKPoint(to.X + ((by.X - to.X) * 2 / 3), to.Y + ((by.Y - to.Y) * 2 / 3)), to);

    /// <summary>The box that the points of a drawn shape count in.</summary>
    private static SKRect Area(ArtSettings own)
    {
        var area = new SKRect(own.Get(0x140, 0), own.Get(0x141, 0), own.Get(0x142, (int)Box), own.Get(0x143, (int)Box));
        return new SKRect(area.Left, area.Top, area.Right > area.Left ? area.Right : area.Left + 1, area.Bottom > area.Top ? area.Bottom : area.Top + 1);
    }

    /// <summary>A shape that was drawn point by point.</summary>
    private static PathOutline? Drawn(ArtSettings own)
    {
        var (count, size, items) = own.List(0x145);
        if (count < 2 || size is not (4 or 8))
        {
            return null;
        }

        count = Math.Min(count, MostPoints);
        var area = Area(own);
        var sums = new Sums(own, area);
        var points = new SKPoint[count];
        var view = new ByteView(items.Span);
        for (var i = 0; i < count; i++)
        {
            points[i] = size == 4
                ? new SKPoint(view.I16(i * 4) - area.Left, view.I16((i * 4) + 2) - area.Top)
                : new SKPoint(sums.Point(view.I32(i * 8)) - area.Left, sums.Point(view.I32((i * 8) + 4)) - area.Top);
        }

        var paths = new List<OutlinePath>();
        var steps = new List<Step>();
        var (filled, stroked) = (true, true);
        void End()
        {
            if (steps.Count > 1)
            {
                paths.Add(new OutlinePath(steps, area.Width, area.Height) { Filled = filled, Stroked = stroked });
            }

            steps = [];
            (filled, stroked) = (true, true);
        }

        var at = 0;
        SKPoint? Next() => at < points.Length ? points[at++] : null;
        void Lines(int many)
        {
            for (; many > 0 && Next() is { } to; many--)
            {
                steps.Add(new Step(steps.Count == 0 ? StepKind.Move : StepKind.Line, to));
            }
        }

        void Curves(int many)
        {
            for (; many > 0 && at + 3 <= points.Length; many--)
            {
                steps.Add(Step.Curve(points[at], points[at + 1], points[at + 2]));
                at += 3;
            }
        }

        var (segments, each, kinds) = own.List(0x146);
        if (segments == 0 || each != 2)
        {
            var shape = own.Get(0x144, 1);
            Lines(1);
            if (shape is 2 or 3)
            {
                Curves(int.MaxValue);
            }
            else
            {
                Lines(int.MaxValue);
            }

            if (shape is 1 or 3)
            {
                steps.Add(Step.Close());
            }
        }

        var list = new ByteView(kinds.Span);
        for (var i = 0; i < segments && each == 2; i++)
        {
            var kind = list.U16(i * 2);
            var many = kind & 0x1FFF;
            switch (kind >> 13)
            {
                case 0:
                    Lines(Math.Max(1, many));
                    break;
                case 1:
                    Curves(Math.Max(1, many));
                    break;
                case 2:
                    if (Next() is { } to)
                    {
                        steps.Add(new Step(StepKind.Move, to));
                    }

                    break;
                case 3 when steps.Count > 0:
                    steps.Add(Step.Close());
                    break;
                case 4:
                    End();
                    break;
                case 5:
                    Special((kind >> 8) & 31, kind & 255);
                    break;
            }
        }

        End();
        return paths.Count == 0 ? null : new PathOutline(paths) { TextArea = TextArea(own, area, sums) };

        void Special(int kind, int many)
        {
            switch (kind)
            {
                case 1 or 2:
                    // Middle, half the size, and then the start and length of the arc in 65536ths of a degree.
                    for (; many >= 3 && at + 3 <= points.Length; many -= 3, at += 3)
                    {
                        var (middle, half, angles) = (points[at], points[at + 1] + new SKPoint(area.Left, area.Top), points[at + 2] + new SKPoint(area.Left, area.Top));
                        Curve(new SKRect(middle.X - half.X, middle.Y - half.Y, middle.X + half.X, middle.Y + half.Y), angles.X / 65536, angles.Y / 65536, kind == 2);
                    }

                    break;
                case 3 or 4 or 5 or 6:
                    // Two corners of the ellipse, and two points that say between which angles.
                    for (; many >= 4 && at + 4 <= points.Length; many -= 4, at += 4)
                    {
                        var box = new SKRect(points[at].X, points[at].Y, points[at + 1].X, points[at + 1].Y).Standardized;
                        float from = Angle(box, points[at + 2]), to = Angle(box, points[at + 3]);
                        var sweep = kind > 4 ? (to - from + 720) % 360 : -((from - to + 720) % 360);
                        Curve(box, from, sweep == 0 ? 360 : sweep, kind is 4 or 6);
                    }

                    break;
                case 7 or 8:
                    // Quarters of ellipses, which leave across and down in turn.
                    var level = kind == 7;
                    for (; many > 0 && Next() is { } to; many--, level = !level)
                    {
                        var from = Last();
                        const float Round = 0.5523f;
                        steps.Add(level
                            ? Step.Curve(new SKPoint(from.X + ((to.X - from.X) * Round), from.Y), new SKPoint(to.X, to.Y - ((to.Y - from.Y) * Round)), to)
                            : Step.Curve(new SKPoint(from.X, from.Y + ((to.Y - from.Y) * Round)), new SKPoint(to.X - ((to.X - from.X) * Round), to.Y), to));
                    }

                    break;
                case 9:
                    for (; many >= 2 && at + 2 <= points.Length; many -= 2, at += 2)
                    {
                        steps.Add(Quad(Last(), points[at], points[at + 1]));
                    }

                    break;
                case 10:
                    filled = false;
                    break;
                case 11:
                    stroked = false;
                    break;
                case 0:
                    break;
                default:
                    // Hints for the editor.
                    break;
            }
        }

        SKPoint Last() => steps.Count == 0 ? default : steps[^1].Kind == StepKind.Curve ? steps[^1].C : steps[^1].A;

        void Curve(SKRect box, float from, float sweep, bool starts)
        {
            if (!(box.Width > 0) || !(box.Height > 0) || !float.IsFinite(from) || !float.IsFinite(sweep))
            {
                return;
            }

            using var path = Paths.Make(p =>
            {
                if (Math.Abs(sweep) >= 359.99f)
                {
                    p.AddOval(box);
                }
                else
                {
                    p.AddArc(box, from, sweep);
                }
            });
            var arc = Steps(path);
            if (arc.Count > 0 && !starts && steps.Count > 0)
            {
                arc[0] = new Step(StepKind.Line, arc[0].A);
            }

            steps.AddRange(arc);
        }
    }

    private static float Angle(SKRect box, SKPoint to) =>
        MathF.Atan2((to.Y - box.MidY) / Math.Max(box.Height, 0.001f), (to.X - box.MidX) / Math.Max(box.Width, 0.001f)) * 180 / MathF.PI;

    private static SKRect? TextArea(ArtSettings own, SKRect area, Sums sums)
    {
        var (count, size, items) = own.List(0x157);
        if (count < 1 || size != 16 || items.Length < 16)
        {
            return null;
        }

        float X(int at) => Math.Clamp((sums.Point(new ByteView(items.Span).I32(at)) - area.Left) / area.Width, 0, 1);
        float Y(int at) => Math.Clamp((sums.Point(new ByteView(items.Span).I32(at)) - area.Top) / area.Height, 0, 1);
        var text = new SKRect(X(0), Y(4), X(8), Y(12));
        return text.Width > 0.02f && text.Height > 0.02f ? text : null;
    }

    /// <summary>The formulas of a drawn shape, which move its points with its handles.</summary>
    private sealed class Sums
    {
        private readonly float[] _results;

        public Sums(ArtSettings own, SKRect area)
        {
            var (count, size, items) = own.List(0x156);
            _results = new float[size == 8 ? Math.Min(count, 4096) : 0];
            var view = new ByteView(items.Span);
            for (var i = 0; i < _results.Length; i++)
            {
                var kind = view.U16(i * 8);
                float a = One(view.U16((i * 8) + 2), 0x2000), b = One(view.U16((i * 8) + 4), 0x4000), c = One(view.U16((i * 8) + 6), 0x8000);
                var result = (kind & 0x1FFF) switch
                {
                    0 => a + b - c,
                    1 => c == 0 ? 0 : a * b / c,
                    2 => (a + b) / 2,
                    3 => Math.Abs(a),
                    4 => Math.Min(a, b),
                    5 => Math.Max(a, b),
                    6 => a > 0 ? b : c,
                    7 => MathF.Sqrt((a * a) + (b * b) + (c * c)),
                    8 => MathF.Atan2(b, a) * 180 / MathF.PI * 65536,
                    9 => a * MathF.Sin(Turned(b)),
                    10 => a * MathF.Cos(Turned(b)),
                    11 => a * MathF.Cos(MathF.Atan2(c, b)),
                    12 => a * MathF.Sin(MathF.Atan2(c, b)),
                    13 => MathF.Sqrt(Math.Max(0, a)),
                    14 => a + ((b - c) * 65536),
                    15 => b == 0 ? 0 : c * MathF.Sqrt(Math.Max(0, 1 - (a / b * (a / b)))),
                    16 => a * MathF.Tan(Turned(b)),
                    _ => 0,
                };
                _results[i] = float.IsFinite(result) ? result : 0;

                float One(int value, int flag) => (kind & flag) == 0 ? (short)value : value switch
                {
                    0x140 => area.Left,
                    0x141 => area.Top,
                    0x142 => area.Right,
                    0x143 => area.Bottom,
                    >= 0x147 and <= 0x14E => own.Get(value, 0),
                    >= 0x400 and < 0x480 when value - 0x400 < i => _results[value - 0x400],
                    _ => 0,
                };
            }

            static float Turned(float angle) => angle / 65536 * MathF.PI / 180;
        }

        /// <summary>Numbers from 0x80000000 on stand for the result of a formula.</summary>
        public float Point(int value) => (value & 0xFFFF0000) == 0x80000000 && (value & 0xFFFF) < _results.Length ? _results[value & 0xFFFF] : value;
    }
}
