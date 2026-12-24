using System.Text;

namespace ConvertUltimator.Core.Converters.Documents.Old;

/// <summary>Title and author, from the part of old Office files that Explorer shows.</summary>
internal static class OldProperties
{
    public static (string? Title, string? Author) Read(CompoundFile file)
    {
        ReadOnlySpan<byte> bytes = file.Stream("\u0005SummaryInformation");
        if (bytes.Length < 48)
        {
            return default;
        }

        var start = bytes.I32(44);
        var set = bytes.Part(start, bytes.Length);
        var encoding = Encoding.Latin1;
        (string? Title, string? Author) found = default;
        var count = Math.Clamp(set.I32(4), 0, 200);
        for (var i = 0; i < count; i++)
        {
            if (set.I32(8 + (i * 8)) == 1)
            {
                int page = set.U16(set.I32(12 + (i * 8)) + 4);
                encoding = (page is 65001 ? Encoding.UTF8 : page is 1200 ? Encoding.Unicode : CodePagesEncodingProvider.Instance.GetEncoding(page)) ?? Encoding.Latin1;
            }
        }

        for (var i = 0; i < count; i++)
        {
            var name = set.I32(8 + (i * 8));
            if (name is 2 or 4)
            {
                var at = set.I32(12 + (i * 8));
                var type = set.I32(at);
                var length = Math.Clamp(set.I32(at + 4), 0, 4000);
                var text = type switch
                {
                    0x1E => encoding.GetString(set.Part(at + 8L, length)),
                    0x1F => Encoding.Unicode.GetString(set.Part(at + 8L, length * 2L)),
                    _ => "",
                };
                var end = text.IndexOf('\0');
                text = (end < 0 ? text : text[..end]).Trim();
                if (text.Length > 0)
                {
                    found = name == 2 ? (text, found.Author) : (found.Title, text);
                }
            }
        }

        return found;
    }
}
