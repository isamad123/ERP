namespace Erp.Hrm.Application.Recruitment;

/// <summary>
/// The file kinds a candidate may send (slice S1.66 Build item 3): PDF, DOC or DOCX, by name and by content, so a file that only claims to be one is refused
/// before it is stored (content-type confusion). The kernel checks the kind again and scans it.
/// </summary>
public static class ResumeFiles
{
    public static bool Acceptable(string fileName, byte[] content)
    {
        var ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => content.AsSpan().StartsWith("%PDF-"u8),
            ".doc" => content.AsSpan().StartsWith(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }),
            ".docx" => content.AsSpan().StartsWith(new byte[] { 0x50, 0x4B, 0x03, 0x04 }),
            _ => false,
        };
    }

    /// <summary>The name without folders or control characters, at most 120 characters, keeping the extension.</summary>
    public static string SafeName(string fileName)
    {
        var name = Path.GetFileName((fileName ?? string.Empty).Replace('\\', '/'));
        name = new string([.. name.Where(c => !char.IsControl(c) && c is not ('/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'))]).Trim();
        var ext = Path.GetExtension(name);
        if (name.Length > 120)
        {
            name = name[..(120 - ext.Length)] + ext;
        }

        return name.Length <= ext.Length ? "resume" + ext : name;
    }
}
