namespace Erp.Kernel.Application.Documents;

/// <summary>
/// Removes the metadata a camera or editor writes into a photograph (slice S1.67a, CR-151; FR-HRM-TFA-64, R-999; review S1.67a H1). JPEG: every segment of the
/// file is read, before, between and after the scans; an application segment is kept only when it is JFIF (APP0), a colour profile (APP2 starting
/// <c>ICC_PROFILE</c>) or Adobe's colour transform (APP14 starting <c>Adobe</c>), and every comment is dropped, which removes EXIF with its GPS position, XMP
/// (also between the scans of a progressive picture), IPTC, maker notes, the multi-picture index and FlashPix data; nothing after the end-of-image that closes the
/// picture is kept (the further images of a multi-picture file, the video of a motion photo). PNG: only the chunks a picture needs are kept (an allow-list), so
/// eXIf, text chunks and any private chunk (content credentials) go. The picture data are copied unchanged. Pure; answers null when the file is not a well-formed
/// JPEG or PNG, so the caller refuses it rather than storing metadata it could not remove.
/// </summary>
public static class ImageMetadata
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The PNG chunks a picture is drawn from; every other chunk is dropped.</summary>
    private static readonly string[] PngPictureChunks = ["IHDR", "PLTE", "IDAT", "IEND", "tRNS", "gAMA", "cHRM", "sRGB", "iCCP", "sBIT", "pHYs", "bKGD"];

    /// <summary>The file without its metadata, or null when it cannot be read as the kind detected (<c>jpeg</c> or <c>png</c>); other kinds are returned as they are.</summary>
    public static byte[]? Strip(string kind, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return kind switch
        {
            "jpeg" => StripJpeg(content),
            "png" => StripPng(content),
            _ => content,
        };
    }

    private static byte[]? StripJpeg(byte[] c)
    {
        if (c.Length < 4 || c[0] != 0xFF || c[1] != 0xD8)
        {
            return null;
        }

        using var output = new MemoryStream(c.Length);
        output.Write(c, 0, 2);
        var i = 2;
        while (i < c.Length)
        {
            if (c[i] != 0xFF)
            {
                return null;
            }

            while (i < c.Length && c[i] == 0xFF)
            {
                i++; // fill bytes
            }

            if (i >= c.Length)
            {
                return null;
            }

            var marker = c[i];
            i++;
            if (marker == 0xD9)
            {
                output.Write([0xFF, 0xD9]);
                return output.ToArray(); // the end of the picture: whatever follows (further images, an appended video) is dropped
            }

            if (marker is >= 0xD0 and <= 0xD7 or 0x01)
            {
                output.Write([0xFF, marker]); // markers without a length
                continue;
            }

            if (marker == 0x00 || i + 2 > c.Length)
            {
                return null;
            }

            var length = (c[i] << 8) | c[i + 1];
            if (length < 2 || i + length > c.Length)
            {
                return null;
            }

            if (KeepJpegSegment(marker, c.AsSpan(i + 2, length - 2)))
            {
                output.Write([0xFF, marker]);
                output.Write(c, i, length);
            }

            i += length;
            if (marker != 0xDA)
            {
                continue;
            }

            // Start of scan: the compressed data run to the next marker that is neither a stuffed byte (FF 00) nor a restart marker; that marker is read as a
            // segment like any other (another scan of a progressive picture, a table, an application segment, or the end of the image).
            var start = i;
            while (true)
            {
                if (i >= c.Length)
                {
                    return null; // no end of image
                }

                if (c[i] != 0xFF)
                {
                    i++;
                    continue;
                }

                var next = i + 1;
                while (next < c.Length && c[next] == 0xFF)
                {
                    next++;
                }

                if (next >= c.Length)
                {
                    return null;
                }

                if (c[next] == 0x00 || c[next] is >= 0xD0 and <= 0xD7)
                {
                    i = next + 1;
                    continue;
                }

                break;
            }

            output.Write(c, start, i - start);
        }

        return null;
    }

    /// <summary>A segment is kept unless it is a comment or an application segment that is not JFIF, a colour profile or Adobe's colour transform.</summary>
    private static bool KeepJpegSegment(byte marker, ReadOnlySpan<byte> payload) => marker switch
    {
        0xE0 => payload.StartsWith("JFIF\0"u8),
        0xE2 => payload.StartsWith("ICC_PROFILE\0"u8),
        0xEE => payload.StartsWith("Adobe"u8),
        >= 0xE1 and <= 0xEF => false,
        0xFE => false,
        _ => true,
    };

    private static byte[]? StripPng(byte[] c)
    {
        if (c.Length < 8 || !c.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            return null;
        }

        using var output = new MemoryStream(c.Length);
        output.Write(c, 0, 8);
        var i = 8;
        while (i < c.Length)
        {
            if (i + 12 > c.Length)
            {
                return null;
            }

            var length = (long)((uint)c[i] << 24 | (uint)c[i + 1] << 16 | (uint)c[i + 2] << 8 | c[i + 3]);
            if (length > c.Length - i - 12)
            {
                return null;
            }

            var type = System.Text.Encoding.ASCII.GetString(c, i + 4, 4);
            var total = 12 + (int)length;
            if (PngPictureChunks.Contains(type, StringComparer.Ordinal))
            {
                output.Write(c, i, total);
            }

            i += total;
            if (type == "IEND")
            {
                return output.ToArray(); // nothing after the end chunk is kept
            }
        }

        return null;
    }
}
