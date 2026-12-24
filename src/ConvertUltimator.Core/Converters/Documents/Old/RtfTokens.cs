namespace ConvertUltimator.Core.Converters.Documents.Old;

internal enum RtfKind
{
    End,
    Open,
    Close,

    /// <summary>Such as \par or \fs24.</summary>
    Word,

    /// <summary>A backslash and one sign, such as \~.</summary>
    Sign,

    /// <summary>One byte written as \'e4.</summary>
    Byte,

    /// <summary>Letters as they are, up to the next mark or line end.</summary>
    Text,

    /// <summary>Bytes as they are, such as those of a picture.</summary>
    Data,
}

/// <summary>Cuts an RTF file into its parts.</summary>
internal sealed class RtfTokens(byte[] bytes)
{
    private const int LongestWord = 32;

    /// <summary>The same few hundred words come again and again.</summary>
    private readonly string[] _known = new string[4096];
    private int _at;

    public RtfKind Kind { get; private set; }

    public string Name { get; private set; } = "";

    /// <summary>The number after a word, the byte or the sign.</summary>
    public int Number { get; private set; }

    public bool HasNumber { get; private set; }

    public ReadOnlySpan<byte> Text => bytes.AsSpan(_from, _length);

    private int _from;
    private int _length;

    public bool Next()
    {
        while (_at < bytes.Length)
        {
            var one = bytes[_at];
            switch (one)
            {
                case (byte)'{':
                    _at++;
                    Kind = RtfKind.Open;
                    return true;
                case (byte)'}':
                    _at++;
                    Kind = RtfKind.Close;
                    return true;
                case (byte)'\\':
                    _at++;
                    if (_at < bytes.Length)
                    {
                        Mark();
                        return true;
                    }

                    break;
                case (byte)'\r' or (byte)'\n' or 0:
                    _at++;
                    break;
                default:
                    _from = _at;
                    var rest = bytes.AsSpan(_at).IndexOfAny("\\{}\r\n\0"u8);
                    _length = rest < 0 ? bytes.Length - _at : rest;
                    _at += _length;
                    Kind = RtfKind.Text;
                    return true;
            }
        }

        Kind = RtfKind.End;
        return false;
    }

    private void Mark()
    {
        var one = bytes[_at];
        if (!char.IsAsciiLetter((char)one))
        {
            _at++;
            if (one == '\'')
            {
                Kind = RtfKind.Byte;
                Number = 0;
                for (var i = 0; i < 2 && _at < bytes.Length && char.IsAsciiHexDigit((char)bytes[_at]); i++)
                {
                    Number = (Number * 16) + Convert.ToInt32(((char)bytes[_at++]).ToString(), 16);
                }

                return;
            }

            Kind = RtfKind.Sign;
            Number = one;
            return;
        }

        var from = _at;
        var hash = 17;
        while (_at < bytes.Length && char.IsAsciiLetter((char)bytes[_at]) && _at - from < LongestWord)
        {
            hash = unchecked((hash * 31) + bytes[_at++]);
        }

        Kind = RtfKind.Word;
        Name = Known(bytes.AsSpan(from, _at - from), hash);
        HasNumber = false;
        Number = 0;
        var minus = _at < bytes.Length && bytes[_at] == '-';
        if (minus && (_at + 1 >= bytes.Length || !char.IsAsciiDigit((char)bytes[_at + 1])))
        {
            return;
        }

        long number = 0;
        for (var i = minus ? _at + 1 : _at; i < bytes.Length && char.IsAsciiDigit((char)bytes[i]); i++)
        {
            number = Math.Min((number * 10) + (bytes[i] - '0'), int.MaxValue);
            HasNumber = true;
            _at = i + 1;
        }

        Number = (int)(minus ? -number : number);
        if (_at < bytes.Length && bytes[_at] == ' ')
        {
            // A space that ends a word is part of it.
            _at++;
        }

        if (Name == "bin")
        {
            Kind = RtfKind.Data;
            _from = _at;
            _length = Math.Clamp(Number, 0, bytes.Length - _at);
            _at += _length;
        }
    }

    private string Known(ReadOnlySpan<byte> word, int hash)
    {
        ref var known = ref _known[(uint)hash % (uint)_known.Length];
        if (known is null || known.Length != word.Length || !System.Text.Ascii.Equals(word, known))
        {
            known = System.Text.Encoding.ASCII.GetString(word);
        }

        return known;
    }
}
