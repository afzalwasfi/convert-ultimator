using System.Globalization;
using System.IO.Compression;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokens;

namespace ConvertUltimator.Core.Converters.Documents.Pdf;

/// <summary>
/// The parts of one or more PDFs that are really used, ready to be changed and written again. Only what can be reached
/// from the start of the file is taken along, so everything left behind by earlier edits is gone.
/// </summary>
internal sealed class PdfObjects
{
    private const int MaxObjects = 5_000_000;
    private const int MaxDepth = 100;
    private const int PerPack = 200;

    /// <summary>How PdfPig reads names that are not in Unicode.</summary>
    private static readonly Encoding Western = CodePagesEncodingProvider.Instance.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ReplacementFallback)!;

    /// <summary>Object number n is at n - 1.</summary>
    public List<IToken> Items { get; } = [];

    public DictionaryToken Catalog { get; set; } = DictionaryToken.Empty;

    public DictionaryToken? Info { get; set; }

    /// <summary>Copies everything the document uses and gives its catalog and details, which now point into this list.</summary>
    public (DictionaryToken Catalog, DictionaryToken? Info) Add(PdfDocument document, CancellationToken ct)
    {
        var numbers = new Dictionary<IndirectReference, int>();
        var waiting = new Queue<(IndirectReference From, int To)>();
        var catalog = Dictionary(document.Structure.Catalog.CatalogDictionary, 0);
        var info = document.Structure.Trailer.Info is { } details && Resolve(Copy(details, 0)) is DictionaryToken d ? d : null;
        Drain();
        if (info is null && document.Structure.Trailer.Info is IndirectReferenceToken later && numbers.TryGetValue(later.Data, out var at))
        {
            info = Items[at - 1] as DictionaryToken;
        }

        return (catalog, info);

        void Drain()
        {
            while (waiting.TryDequeue(out var next))
            {
                ct.ThrowIfCancellationRequested();
                IToken token;
                try
                {
                    token = document.Structure.GetObject(next.From)?.Data ?? NullToken.Instance;
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    // A reference to nothing means "null" in a PDF.
                    token = NullToken.Instance;
                }

                Items[next.To - 1] = Copy(token, 0);
            }
        }

        DictionaryToken Dictionary(DictionaryToken token, int depth) => new(token.Data.ToDictionary(p => NameToken.Create(p.Key), p => Copy(p.Value, depth + 1)));

        IToken Copy(IToken token, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new ConversionException(PdfSource.Damaged);
            }

            switch (token)
            {
                case IndirectReferenceToken reference:
                    if (!numbers.TryGetValue(reference.Data, out var number))
                    {
                        if (Items.Count >= MaxObjects)
                        {
                            throw new ConversionException("This PDF has too many parts to work with.");
                        }

                        Items.Add(NullToken.Instance);
                        numbers[reference.Data] = number = Items.Count;
                        waiting.Enqueue((reference.Data, number));
                    }

                    return To(number);
                case DictionaryToken dictionary:
                    return Dictionary(dictionary, depth);
                case ArrayToken array:
                    return new ArrayToken([.. array.Data.Select(i => Copy(i, depth + 1))]);
                case StreamToken stream:
                    return new StreamToken(Dictionary(stream.StreamDictionary, depth), stream.Data);
                case ObjectToken inner:
                    return Copy(inner.Data, depth + 1);
                default:
                    return token;
            }
        }
    }

    public static IndirectReferenceToken To(int number) => new(new IndirectReference(number, 0));

    public IndirectReferenceToken Append(IToken token)
    {
        Items.Add(token);
        return To(Items.Count);
    }

    /// <summary>Follows references to the thing itself.</summary>
    public IToken? Resolve(IToken? token)
    {
        for (var i = 0; i < 20 && token is IndirectReferenceToken reference; i++)
        {
            token = reference.Data.ObjectNumber is > 0 and var n && n <= Items.Count ? Items[(int)n - 1] : null;
        }

        return token is NullToken or IndirectReferenceToken ? null : token;
    }

    public IToken? Get(DictionaryToken dictionary, string key) => Resolve(dictionary.Data.GetValueOrDefault(key));

    public string? Name(DictionaryToken dictionary, string key) => (Get(dictionary, key) as NameToken)?.Data;

    public int Number(DictionaryToken dictionary, string key, int other = 0) => Get(dictionary, key) is NumericToken n && Math.Abs(n.Data) < int.MaxValue ? (int)n.Data : other;

    /// <summary>Changes references everywhere, for example to point to the one copy that is kept.</summary>
    public void Redirect(IReadOnlyDictionary<int, int> moves)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            Items[i] = Moved(Items[i]);
        }

        Catalog = (DictionaryToken)Moved(Catalog);

        IToken Moved(IToken token) => token switch
        {
            IndirectReferenceToken r => moves.TryGetValue((int)r.Data.ObjectNumber, out var to) ? To(to) : r,
            DictionaryToken d => new DictionaryToken(d.Data.ToDictionary(p => NameToken.Create(p.Key), p => Moved(p.Value))),
            ArrayToken a => new ArrayToken([.. a.Data.Select(Moved)]),
            StreamToken s => new StreamToken((DictionaryToken)Moved(s.StreamDictionary), s.Data),
            _ => token,
        };
    }

    // ---- Writing ----

    /// <summary>Writes a PDF 1.5 or later, which can pack its many small objects together.</summary>
    public void Save(string path, CancellationToken ct)
    {
        var used = Used();
        var order = new List<int>();
        var numbers = new Dictionary<int, int>();
        foreach (var i in Enumerable.Range(1, Items.Count).Where(i => used[i]))
        {
            order.Add(i);
            numbers[i] = order.Count;
        }

        // Type, then place in the file or number of the pack, then place in the pack.
        var places = new List<(byte Kind, long Where, int Index)> { (0, 0, 65535) };
        places.AddRange(Enumerable.Repeat(((byte)0, 0L, 0), order.Count));

        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        file.Write("%PDF-1.7\n%\u00E2\u00E3\u00CF\u00D3\n"u8);
        var small = new List<(int Number, byte[] Text)>();
        foreach (var old in order)
        {
            ct.ThrowIfCancellationRequested();
            var number = numbers[old];
            if (Items[old - 1] is StreamToken stream)
            {
                places[number] = (1, file.Position, 0);
                WriteStream(number, Bytes(stream.StreamDictionary.With("Length", new NumericToken(stream.Data.Length)), numbers), stream.Data.Span);
            }
            else
            {
                small.Add((number, Bytes(Items[old - 1], numbers)));
            }
        }

        small.Add((Reserve(), Bytes(Catalog, numbers)));
        var root = small[^1].Number;
        var info = 0;
        if (Info is { Data.Count: > 0 })
        {
            small.Add((info = Reserve(), Bytes(Info, numbers)));
        }

        foreach (var pack in small.Chunk(PerPack))
        {
            var number = Reserve();
            var (index, body) = (new StringBuilder(), new MemoryStream());
            for (var i = 0; i < pack.Length; i++)
            {
                index.Append(CultureInfo.InvariantCulture, $"{pack[i].Number} {body.Position} ");
                body.Write(pack[i].Text);
                body.WriteByte((byte)'\n');
                places[pack[i].Number] = (2, number, i);
            }

            var head = Encoding.ASCII.GetBytes(index.ToString());
            var data = Packed([.. head, .. body.ToArray()]);
            places[number] = (1, file.Position, 0);
            WriteStream(number, Encoding.ASCII.GetBytes($"<</Type/ObjStm/N {pack.Length}/First {head.Length}/Filter/FlateDecode/Length {data.Length}>>"), data);
        }

        var last = Reserve();
        var start = file.Position;
        places[last] = (1, start, 0);
        var table = new byte[places.Count * 11];
        for (var i = 0; i < places.Count; i++)
        {
            var (kind, where, index) = places[i];
            table[i * 11] = kind;
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(table.AsSpan((i * 11) + 1), where);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan((i * 11) + 9), (ushort)index);
        }

        var packed = Packed(table);
        WriteStream(last, Encoding.ASCII.GetBytes($"<</Type/XRef/Size {places.Count}/W[1 8 2]/Root {root} 0 R{(info > 0 ? $"/Info {info} 0 R" : string.Empty)}/Filter/FlateDecode/Length {packed.Length}>>"), packed);
        file.Write(Encoding.ASCII.GetBytes($"startxref\n{start}\n%%EOF\n"));

        int Reserve()
        {
            places.Add((0, 0, 0));
            return places.Count - 1;
        }

        void WriteStream(int number, byte[] dictionary, ReadOnlySpan<byte> data)
        {
            file.Write(Encoding.ASCII.GetBytes($"{number} 0 obj\n"));
            file.Write(dictionary);
            file.Write("\nstream\n"u8);
            file.Write(data);
            file.Write("\nendstream\nendobj\n"u8);
        }
    }

    public static byte[] Packed(ReadOnlySpan<byte> data)
    {
        using var result = new MemoryStream();
        using (var packer = new ZLibStream(result, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            packer.Write(data);
        }

        return result.ToArray();
    }

    private bool[] Used()
    {
        var used = new bool[Items.Count + 1];
        var waiting = new Stack<IToken>();
        waiting.Push(Catalog);
        if (Info is not null)
        {
            waiting.Push(Info);
        }

        while (waiting.TryPop(out var token))
        {
            switch (token)
            {
                case IndirectReferenceToken reference:
                    if (reference.Data.ObjectNumber is > 0 and var n && n <= Items.Count && !used[n])
                    {
                        used[n] = true;
                        waiting.Push(Items[(int)n - 1]);
                    }

                    break;
                case DictionaryToken dictionary:
                    foreach (var value in dictionary.Data.Values)
                    {
                        waiting.Push(value);
                    }

                    break;
                case ArrayToken array:
                    foreach (var value in array.Data)
                    {
                        waiting.Push(value);
                    }

                    break;
                case StreamToken stream:
                    waiting.Push(stream.StreamDictionary);
                    break;
            }
        }

        return used;
    }

    /// <summary>The object as it stands in a file.</summary>
    public static byte[] Bytes(IToken token, IReadOnlyDictionary<int, int>? numbers = null)
    {
        using var result = new MemoryStream();
        Write(token);
        return result.ToArray();

        void Text(string text) => result.Write(Encoding.ASCII.GetBytes(text));

        void Write(IToken item)
        {
            switch (item)
            {
                case NameToken name:
                    WriteName(name.Data);
                    break;
                case NumericToken number:
                    Text(number.HasDecimalPlaces ? number.Data.ToString("0.########", CultureInfo.InvariantCulture) : number.Data.ToString("0", CultureInfo.InvariantCulture));
                    break;
                case BooleanToken boolean:
                    Text(boolean.Data ? "true" : "false");
                    break;
                case StringToken text:
                    WriteString(text.GetBytes());
                    break;
                case HexToken hex:
                    WriteString(hex.Bytes);
                    break;
                case IndirectReferenceToken reference:
                    var to = (int)reference.Data.ObjectNumber;
                    Text(numbers is null ? $"{to} 0 R" : numbers.TryGetValue(to, out var known) ? $"{known} 0 R" : "null");
                    break;
                case ArrayToken array:
                    Text("[");
                    for (var i = 0; i < array.Data.Count; i++)
                    {
                        if (i > 0)
                        {
                            Text(" ");
                        }

                        Write(array.Data[i]);
                    }

                    Text("]");
                    break;
                case DictionaryToken dictionary:
                    Text("<<");
                    foreach (var (key, value) in dictionary.Data)
                    {
                        WriteName(key);
                        Text(" ");
                        Write(value);
                    }

                    Text(">>");
                    break;
                default:
                    Text("null");
                    break;
            }
        }

        void WriteName(string name)
        {
            byte[] bytes;
            try
            {
                bytes = Western.GetBytes(name);
            }
            catch (EncoderFallbackException)
            {
                bytes = Encoding.UTF8.GetBytes(name);
            }

            result.WriteByte((byte)'/');
            foreach (var b in bytes)
            {
                if (b is <= 32 or >= 127 || "#()<>[]{}/%".Contains((char)b, StringComparison.Ordinal))
                {
                    Text("#" + b.ToString("X2", CultureInfo.InvariantCulture));
                }
                else
                {
                    result.WriteByte(b);
                }
            }
        }

        void WriteString(ReadOnlySpan<byte> bytes)
        {
            result.WriteByte((byte)'(');
            foreach (var b in bytes)
            {
                if (b is (byte)'(' or (byte)')' or (byte)'\\')
                {
                    result.WriteByte((byte)'\\');
                }

                if (b == '\r')
                {
                    // A bare one would be read as a new line.
                    Text("\\r");
                }
                else
                {
                    result.WriteByte(b);
                }
            }

            result.WriteByte((byte)')');
        }
    }
}
