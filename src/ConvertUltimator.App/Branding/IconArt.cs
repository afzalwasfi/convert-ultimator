using System.Globalization;
using Avalonia;
using Avalonia.Media;

namespace ConvertUltimator.App.Branding;

/// <summary>
/// The Convert Ultimator mark: on a carton orange tile, a square turns into a circle, with an arrow in it that
/// points onward. Drawn from a few shapes on a 256 grid; every edge is snapped to whole pixels below 128 px so
/// small sizes stay crisp.
/// </summary>
public static class IconArt
{
    private static readonly Color TileTop = Color.Parse("#DB4A05");
    private static readonly Color TileBottom = Color.Parse("#AD3400");
    private static readonly Color Paper = Color.Parse("#FFFAF7");
    private static readonly Color Ink = Color.Parse("#C23C00");
    private const double OldOpacity = 0.46;

    private static readonly Rect Tile = new(8, 8, 240, 240);
    private const double TileRadius = 56;
    private static readonly Rect Square = new(44, 44, 116, 116);
    private const double SquareRadius = 18;
    private static readonly Rect Circle = new(84, 84, 128, 128);

    // The arrow inside the circle: a stem and a head.
    private const double ArrowLeft = 116;
    private const double ArrowRight = 180;
    private const double ArrowReach = 27;
    private const double ArrowStroke = 18;

    /// <summary>Draws the icon filling a size x size square at the origin.</summary>
    /// <param name="bare">Without the tile, for the orange band, where the tile would vanish.</param>
    public static void Draw(DrawingContext context, int size, bool bare = false)
    {
        if (bare)
        {
            // The shapes alone fill the square.
            using (context.PushTransform(Matrix.CreateTranslation(-Square.Left, -Square.Top) * Matrix.CreateScale(size / (Circle.Right - Square.Left), size / (Circle.Right - Square.Left))))
            {
                DrawMark(context, 1, snap: false, 256);
            }

            return;
        }

        var k = size / 256.0;
        var snap = size < 128;
        var tile = size < 32 ? new Rect(0, 0, size, size) : Fit(Tile, k, snap);
        var fill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(TileTop, 0), new GradientStop(TileBottom, 1) },
        };
        context.DrawRectangle(fill, null, tile, TileRadius * k, TileRadius * k);
        DrawMark(context, k, snap, size);
    }

    private static double Snap(double v, double k, bool snap) => snap ? Math.Round(v * k, MidpointRounding.AwayFromZero) : v * k;

    private static Rect Fit(Rect r, double k, bool snap) =>
        new(new Point(Snap(r.Left, k, snap), Snap(r.Top, k, snap)), new Point(Snap(r.Right, k, snap), Snap(r.Bottom, k, snap)));

    private static void DrawMark(DrawingContext context, double k, bool snap, int size)
    {
        var circle = Fit(Circle, k, snap);
        var gap = Math.Max(1, Snap(10, k, snap));

        // The square shows only outside a gap around the circle.
        var old = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(Fit(Square, k, snap), SquareRadius * k, SquareRadius * k),
            new EllipseGeometry(circle.Inflate(gap)));
        context.DrawGeometry(new SolidColorBrush(Paper, OldOpacity), null, old);
        context.DrawEllipse(new SolidColorBrush(Paper), null, circle);

        var stroke = snap ? Math.Max(size < 24 ? 1.6 : 2, Math.Round(ArrowStroke * k)) : ArrowStroke * k;
        var y = circle.Center.Y;
        var tip = ArrowRight * k;
        var reach = ArrowReach * k;
        var arrow = new StreamGeometry();
        using (var g = arrow.Open())
        {
            g.BeginFigure(new Point(ArrowLeft * k, y), false);
            g.LineTo(new Point(tip, y));
            g.EndFigure(false);
            g.BeginFigure(new Point(tip - reach, y - reach), false);
            g.LineTo(new Point(tip, y));
            g.LineTo(new Point(tip - reach, y + reach));
            g.EndFigure(false);
        }

        context.DrawGeometry(null, new Pen(new SolidColorBrush(Ink), stroke, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), arrow);
    }

    /// <summary>The same shapes as SVG.</summary>
    public static string ToSvg()
    {
        static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        static string N(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
        static string Box(Rect r, double radius) =>
            $"x=\"{N(r.X)}\" y=\"{N(r.Y)}\" width=\"{N(r.Width)}\" height=\"{N(r.Height)}\" rx=\"{N(radius)}\"";
        var (x, y, r) = (Circle.Center.X, Circle.Center.Y, Circle.Width / 2);
        return $"""
            <svg xmlns="http://www.w3.org/2000/svg" width="256" height="256" viewBox="0 0 256 256">
              <title>Convert Ultimator</title>
              <defs>
                <linearGradient id="tile" x1="0" y1="0" x2="0" y2="1">
                  <stop offset="0" stop-color="{Hex(TileTop)}"/>
                  <stop offset="1" stop-color="{Hex(TileBottom)}"/>
                </linearGradient>
                <mask id="gap">
                  <rect width="256" height="256" fill="#fff"/>
                  <circle cx="{N(x)}" cy="{N(y)}" r="{N(r + 10)}" fill="#000"/>
                </mask>
              </defs>
              <rect {Box(Tile, TileRadius)} fill="url(#tile)"/>
              <rect {Box(Square, SquareRadius)} fill="{Hex(Paper)}" fill-opacity="{N(OldOpacity)}" mask="url(#gap)"/>
              <circle cx="{N(x)}" cy="{N(y)}" r="{N(r)}" fill="{Hex(Paper)}"/>
              <path d="M{N(ArrowLeft)},{N(y)} H{N(ArrowRight)} M{N(ArrowRight - ArrowReach)},{N(y - ArrowReach)} L{N(ArrowRight)},{N(y)} L{N(ArrowRight - ArrowReach)},{N(y + ArrowReach)}" fill="none" stroke="{Hex(Ink)}" stroke-width="{N(ArrowStroke)}" stroke-linecap="round" stroke-linejoin="round"/>
            </svg>

            """;
    }
}
