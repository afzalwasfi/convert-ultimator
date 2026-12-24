using System.Globalization;

namespace ConvertUltimator.Core.Converters.Documents.Layout.Shapes;

/// <summary>Works out the formulas of shapes. Dividing by nothing gives 0, as shapes without a width are allowed.</summary>
internal sealed class Sums
{
    /// <summary>A whole turn.</summary>
    public const double Circle = 21_600_000;

    private readonly Dictionary<string, double> _values = new(StringComparer.Ordinal);

    public Sums(double width, double height)
    {
        var least = Math.Min(width, height);
        var most = Math.Max(width, height);
        foreach (var (name, value) in new (string, double)[]
        {
            ("w", width), ("h", height), ("l", 0), ("t", 0), ("r", width), ("b", height), ("hc", width / 2), ("vc", height / 2), ("ss", least), ("ls", most),
            ("cd2", Circle / 2), ("cd4", Circle / 4), ("cd8", Circle / 8), ("3cd4", Circle * 3 / 4), ("3cd8", Circle * 3 / 8), ("5cd8", Circle * 5 / 8), ("7cd8", Circle * 7 / 8),
        })
        {
            _values[name] = value;
        }

        foreach (var part in new[] { 2, 3, 4, 5, 6, 8, 10, 12, 16, 32 })
        {
            _values["wd" + part.ToString(CultureInfo.InvariantCulture)] = width / part;
            _values["hd" + part.ToString(CultureInfo.InvariantCulture)] = height / part;
            _values["ssd" + part.ToString(CultureInfo.InvariantCulture)] = least / part;
        }
    }

    public double this[string name]
    {
        get => _values.TryGetValue(name, out var value) ? value : double.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;
        set => _values[name] = double.IsFinite(value) ? value : 0;
    }

    /// <summary>The place on an ellipse that is seen from its middle at this angle, in radians of the circle it was stretched from.</summary>
    public static double OnEllipse(double rx, double ry, double angle)
    {
        var place = Math.Atan2(rx * Math.Sin(angle), ry * Math.Cos(angle));
        return place + (2 * Math.PI * Math.Round((angle - place) / (2 * Math.PI)));
    }

    /// <summary>The other way round, in 60000ths of a degree.</summary>
    public static double Seen(double rx, double ry, double place) => Math.Atan2(ry * Math.Sin(place), rx * Math.Cos(place)) / (2 * Math.PI) * Circle;

    /// <summary>A formula as files have it: "*/ w adj1 100000".</summary>
    public double Guide(string formula)
    {
        var words = formula.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        double V(int i) => i < words.Length ? this[words[i]] : 0;
        return words.Length == 0 ? 0 : words[0] switch
        {
            "val" => V(1),
            "*/" => Divide(V(1) * V(2), V(3)),
            "+-" => V(1) + V(2) - V(3),
            "+/" => Divide(V(1) + V(2), V(3)),
            "?:" => V(1) > 0 ? V(2) : V(3),
            _ => Call(words[0], [V(1), V(2), V(3)]),
        };
    }

    /// <summary>A formula as this app writes it: "w*adj1/100000".</summary>
    public double Work(string formula)
    {
        var at = 0;
        var value = Sum(formula, ref at);
        return double.IsFinite(value) ? value : 0;
    }

    private static double Divide(double a, double b) => b == 0 ? 0 : a / b;

    private double Sum(string s, ref int at)
    {
        var value = Product(s, ref at);
        while (at < s.Length && s[at] is '+' or '-')
        {
            var plus = s[at++] == '+';
            var next = Product(s, ref at);
            value += plus ? next : -next;
        }

        return value;
    }

    private double Product(string s, ref int at)
    {
        var value = One(s, ref at);
        while (at < s.Length && s[at] is '*' or '/')
        {
            var times = s[at++] == '*';
            var next = One(s, ref at);
            value = times ? value * next : Divide(value, next);
        }

        return value;
    }

    private double One(string s, ref int at)
    {
        if (s[at] == '-')
        {
            at++;
            return -One(s, ref at);
        }

        if (s[at] == '(')
        {
            at++;
            var inside = Sum(s, ref at);
            at++;
            return inside;
        }

        var start = at;
        while (at < s.Length && (char.IsAsciiLetterOrDigit(s[at]) || s[at] == '.'))
        {
            at++;
        }

        var word = s[start..at];
        if (at < s.Length && s[at] == '(')
        {
            var values = new List<double>();
            do
            {
                at++;
                values.Add(Sum(s, ref at));
            }
            while (s[at] == ',');
            at++;
            return Call(word, values);
        }

        return word[^1] == 'd' && double.TryParse(word[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees) ? degrees * 60000 : this[word];
    }

    private static double Call(string name, IReadOnlyList<double> v)
    {
        double Angle(int i) => v[i] / Circle * 2 * Math.PI;
        return name switch
        {
            "abs" => Math.Abs(v[0]),
            "min" => Math.Min(v[0], v[1]),
            "max" => Math.Max(v[0], v[1]),
            "pin" => v[1] < v[0] ? v[0] : v[1] > v[2] ? v[2] : v[1],
            "if" => v[0] > 0 ? v[1] : v[2],
            "sqrt" => Math.Sqrt(Math.Max(0, v[0])),
            "sin" => v[0] * Math.Sin(Angle(1)),
            "cos" => v[0] * Math.Cos(Angle(1)),
            "tan" => v[0] * Math.Tan(Angle(1)),
            "at2" => Math.Atan2(v[1], v[0]) / (2 * Math.PI) * Circle,
            "cat2" => v[0] * Math.Cos(Math.Atan2(v[2], v[1])),
            "sat2" => v[0] * Math.Sin(Math.Atan2(v[2], v[1])),
            "mod" => Math.Sqrt((v[0] * v[0]) + (v[1] * v[1]) + (v[2] * v[2])),
            "ellx" => v[0] * Math.Cos(OnEllipse(v[0], v[1], Angle(2))),
            "elly" => v[1] * Math.Sin(OnEllipse(v[0], v[1], Angle(2))),
            _ => 0,
        };
    }
}
