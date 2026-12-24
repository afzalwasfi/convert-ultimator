namespace ConvertUltimator.Core.Converters.Images;

/// <summary>Looks inside a JPEG without decoding it.</summary>
internal static class JpegFile
{
    /// <summary>The file without camera, location and author details; the picture itself stays bit for bit the same.</summary>
    /// <returns>Null when the file is not laid out as expected.</returns>
    public static byte[]? WithoutDetails(byte[] data)
    {
        using var result = new MemoryStream(data.Length);
        result.Write(data, 0, 2);
        for (var at = 2; at + 4 <= data.Length;)
        {
            if (data[at] != 0xFF)
            {
                return null;
            }

            var marker = data[at + 1];
            if (marker == 0xFF)
            {
                // Padding.
                at++;
                continue;
            }

            if (marker == 0xDA)
            {
                // Phones append whole videos and depth maps after the picture.
                var end = End(data, at);
                if (end < 0)
                {
                    return null;
                }

                result.Write(data, at, end - at);
                return result.ToArray();
            }

            var next = at + 2 + ((data[at + 2] << 8) | data[at + 3]);
            if (next > data.Length || next < at + 4)
            {
                return null;
            }

            // Needed to show it right: APP0 (JFIF), APP2 with a colour profile, APP14 (Adobe colours).
            var keep = marker is not (>= 0xE1 and <= 0xEF) and not 0xFE
                || marker == 0xEE
                || (marker == 0xE2 && data.AsSpan(at + 4).StartsWith("ICC_PROFILE"u8));
            if (keep)
            {
                result.Write(data, at, next - at);
            }

            at = next;
        }

        return null;
    }

    /// <summary>Where the picture that has a scan at <paramref name="at"/> ends, or -1 when it is cut off.</summary>
    private static int End(byte[] data, int at)
    {
        while (at + 1 < data.Length)
        {
            var step = data.AsSpan(at).IndexOf((byte)0xFF);
            if (step < 0 || at + step + 1 >= data.Length)
            {
                return -1;
            }

            at += step;
            switch (data[at + 1])
            {
                case 0xD9:
                    return at + 2;
                case 0xFF:
                    at++;
                    break;
                case 0x00 or (>= 0xD0 and <= 0xD7):
                    at += 2;
                    break;
                default:
                    if (at + 4 > data.Length)
                    {
                        return -1;
                    }

                    at += 2 + ((data[at + 2] << 8) | data[at + 3]);
                    break;
            }
        }

        return -1;
    }
}
