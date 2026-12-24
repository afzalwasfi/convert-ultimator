using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Slides;

internal enum ScriptKind
{
    /// <summary>Fits with whatever is around it, such as spaces and digits.</summary>
    Any,
    Latin,
    Chinese,
    Japanese,
    Korean,
    Complex,
}

/// <summary>Chinese, Japanese, Korean, Arabic and the like have fonts of their own next to the Latin one.</summary>
internal static class Scripts
{
    /// <summary>Cuts a text where its script changes.</summary>
    public static IEnumerable<(string Text, ScriptKind Kind)> Split(string text)
    {
        var start = 0;
        var script = ScriptKind.Any;
        for (var i = 0; i < text.Length;)
        {
            var rune = Rune.TryGetRuneAt(text, i, out var there) ? there : Rune.ReplacementChar;
            var now = Kind(rune.Value);
            if (now != ScriptKind.Any && now != script)
            {
                if (i > start)
                {
                    yield return (text[start..i], script);
                }

                start = i;
                script = now;
            }

            i += rune.Utf16SequenceLength;
        }

        if (start < text.Length)
        {
            yield return (text[start..], script);
        }
    }

    private static ScriptKind Kind(int c) => c switch
    {
        ' ' or (>= 0x2000 and <= 0x206F) or (>= '0' and <= '9') => ScriptKind.Any,
        (>= 0x590 and <= 0x8FF) or (>= 0xFB1D and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFC) => ScriptKind.Complex,
        >= 0x3040 and <= 0x30FF => ScriptKind.Japanese,
        (>= 0xAC00 and <= 0xD7A3) or (>= 0x1100 and <= 0x11FF) => ScriptKind.Korean,
        (>= 0x2E80 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0xFF00 and <= 0xFFEF) or (>= 0x20000 and <= 0x3FFFF) => ScriptKind.Chinese,
        _ => ScriptKind.Latin,
    };
}
