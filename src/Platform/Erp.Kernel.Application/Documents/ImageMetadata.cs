namespace Erp.Kernel.Application.Documents;

/// <summary>
/// Removes the metadata a camera or editor writes into a photograph (slice S1.67a, CR-151; FR-HRM-TFA-64, R-999): from a JPEG every APPn segment but JFIF (APP0), the
/// colour profile (APP2) and Adobe's colour transform (APP14), and every comment (COM), which removes EXIF with its GPS position, XMP, IPTC and maker notes; from a
/// PNG the eXIf, tEXt, zTXt and iTXt chunks. The picture data are copied unchanged. Pure; answers null when the file is not a well-formed JPEG or PNG, so the caller
/// refuses it rather than storing metadata it could not remove.
/// </summary>
public static class ImageMetadata
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly string[] PngMetadataChunks = ["eXIf", "tEXt", "zTXt", "iTXt"];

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
                return output.ToArray(); // end of image without scan data: nothing more to copy
            }

            if (marker is >= 0xD0 and <= 0xD7 or 0x01)
            {
                output.Write([0xFF, marker]); // markers without a length
                continue;
            }

            if (i + 2 > c.Length)
            {
                return null;
            }

            var length = (c[i] << 8) | c[i + 1];
            if (length < 2 || i + length > c.Length)
            {
                return null;
            }

            var keep = !(marker is >= 0xE1 and <= 0xEF && marker is not 0xE2 and not 0xEE) && marker != 0xFE;
            if (keep)
            {
                output.Write([0xFF, marker]);
                output.Write(c, i, length);
            }

            i += length;
            if (marker == 0xDA)
            {
                output.Write(c, i, c.Length - i); // start of scan: the compressed picture and everything after it are copied unchanged
                return output.ToArray();
            }
        }

        return null;
    }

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
            if (!PngMetadataChunks.Contains(type, StringComparer.Ordinal))
            {
                output.Write(c, i, total);
            }

            i += total;
            if (type == "IEND")
            {
                return output.ToArray();
            }
        }

        return null;
    }
}
