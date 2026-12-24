using System.Globalization;
using System.Xml.Linq;

namespace ConvertUltimator.Core.Converters.Documents.Slides.Odp;

/// <summary>Works out the formulas of drawn shapes: "if(?f3 -$0 ,$0 ,?f3 )*logwidth/2".</summary>
internal sealed class OdfSums
{
    private const int Deepest = 120;

    private readonly Dictionary<string, string> _formulas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _done = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _words;
    private readonly List<double> _changes;
    private int _depth;

    /// <param name="width">Of the shape, in hundredths of a millimetre.</param>
    public OdfSums(XElement geometry, double width, double height, double left, double top, double viewWidth, double viewHeight)
    {
        _changes = Odf.Numbers(geometry.Get("draw:modifiers"));
        _words = new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["left"] = left, ["top"] = top, ["right"] = left + viewWidth, ["bottom"] = top + viewHeight, ["width"] = viewWidth, ["height"] = viewHeight,
            ["logwidth"] = width, ["logheight"] = height, ["pi"] = Math.PI, ["hasstroke"] = 1, ["hasfill"] = 1,
            ["xstretch"] = Odf.Number(geometry.Get("draw:path-stretchpoint-x")) ?? 0, ["ystretch"] = Odf.Number(geometry.Get("draw:path-stretchpoint-y")) ?? 0,
        };
        foreach (var equation in geometry.All("draw:equation").Take(10_000))
        {
            _formulas.TryAdd(equation.Get("draw:name") ?? string.Empty, equation.Get("draw:formula") ?? "0");
        }
    }

    /// <summary>A number, "$1" for a changeable value or "?f3" for a formula.</summary>
    public double this[string word]
    {
        get
        {
            var value = word switch
            {
                ['$', .. var place] => Change(place),
                ['?', .. var name] => Formula(name),
                _ => Odf.Number(word) ?? (_words.TryGetValue(word, out var known) ? known : 0),
            };
            return double.IsFinite(value) ? value : 0;
        }
    }

    private double Change(string place) => int.TryParse(place, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number < _changes.Count ? _changes[number] : 0;

    private double Formula(string name)
    {
        if (_done.TryGetValue(name, out var done))
        {
            return done;
        }

        // Counts as 0 while it is being worked out, so formulas that need each other come to an end.
        _done[name] = 0;
        if (!_formulas.TryGetValue(name, out var formula) || _depth >= Deepest)
        {
            return 0;
        }

        _depth++;
        var at = 0;
        var value = Sum(formula, ref at);
        _depth--;
        return _done[name] = double.IsFinite(value) ? value : 0;
    }

    private static void Skip(string s, ref int at)
    {
        while (at < s.Length && char.IsWhiteSpace(s[at]))
        {
            at++;
        }
    }

    private static bool Next(string s, ref int at, char sign)
    {
        Skip(s, ref at);
        if (at < s.Length && s[at] == sign)
        {
            at++;
            return true;
        }

        return false;
    }

    private double Sum(string s, ref int at)
    {
        var value = Product(s, ref at);
        while (true)
        {
            if (Next(s, ref at, '+'))
            {
                value += Product(s, ref at);
            }
            else if (Next(s, ref at, '-'))
            {
                value -= Product(s, ref at);
            }
            else
            {
                return value;
            }
        }
    }

    private double Product(string s, ref int at)
    {
        var value = One(s, ref at);
        while (true)
        {
            if (Next(s, ref at, '*'))
            {
                value *= One(s, ref at);
            }
            else if (Next(s, ref at, '/'))
            {
                var by = One(s, ref at);
                value = by == 0 ? 0 : value / by;
            }
            else
            {
                return value;
            }
        }
    }

    private double One(string s, ref int at)
    {
        if (_depth > Deepest)
        {
            at = s.Length;
            return 0;
        }

        _depth++;
        try
        {
            if (Next(s, ref at, '-'))
            {
                return -One(s, ref at);
            }

            if (Next(s, ref at, '+'))
            {
                return One(s, ref at);
            }

            if (Next(s, ref at, '('))
            {
                var inside = Sum(s, ref at);
                Next(s, ref at, ')');
                return inside;
            }

            var start = at;
            while (at < s.Length && (char.IsAsciiLetterOrDigit(s[at]) || s[at] is '.' or '?' or '$' || (s[at] is '-' or '+' && at > start && s[at - 1] is 'e' or 'E' && char.IsAsciiDigit(s[start]))))
            {
                at++;
            }

            if (at == start)
            {
                // Something unknown: the rest can't be made sense of.
                at = s.Length;
                return 0;
            }

            var word = s[start..at];
            if (!Next(s, ref at, '('))
            {
                return this[word];
            }

            var values = new List<double>();
            do
            {
                values.Add(Sum(s, ref at));
            }
            while (Next(s, ref at, ',') && values.Count < 10);
            Next(s, ref at, ')');
            double V(int i) => i < values.Count ? values[i] : 0;
            return word switch
            {
                "abs" => Math.Abs(V(0)),
                "sqrt" => Math.Sqrt(Math.Max(0, V(0))),
                "sin" => Math.Sin(V(0)),
                "cos" => Math.Cos(V(0)),
                "tan" => Math.Tan(V(0)),
                "atan" => Math.Atan(V(0)),
                "atan2" => Math.Atan2(V(0), V(1)),
                "min" => Math.Min(V(0), V(1)),
                "max" => Math.Max(V(0), V(1)),
                "if" => V(0) > 0 ? V(1) : V(2),
                _ => 0,
            };
        }
        finally
        {
            _depth--;
        }
    }
}
