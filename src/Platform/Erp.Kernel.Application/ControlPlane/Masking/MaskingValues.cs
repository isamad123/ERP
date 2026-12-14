using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Erp.Kernel.Application.ControlPlane.Masking;

/// <summary>
/// The fake values of a masked copy (slice S1.63b, Build item 7, FR-KRN-TEN-05). Every value is deterministic for one copy: it is derived with HMAC-SHA-256 from
/// the original and the copy's own random secret, so the same original gives the same fake everywhere in that copy (joins, lookups and a person's name stay
/// consistent) while a different copy, or anyone without the secret, cannot map a fake back. The secret is never stored. Pure: no database, no clock.
/// </summary>
public sealed class MaskingValues
{
    /// <summary>Clearly invented given and family names (not a list of the customer's people); a name is mapped word by word.</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        "Avery", "Blake", "Casey", "Dana", "Ellis", "Finley", "Gray", "Harper", "Indigo", "Jules", "Kendall", "Lane", "Morgan", "Noel", "Oakley", "Parker",
        "Quinn", "Reese", "Sage", "Tatum", "Umber", "Vale", "Wren", "Yael", "Zion", "Arden", "Bellamy", "Carrow", "Darby", "Emerson", "Fallon", "Greer",
        "Hollis", "Ivory", "Jaden", "Kit", "Linden", "Marlow", "Nova", "Orion", "Pace", "Rowan", "Shiloh", "Teagan", "Ulric", "Vesper", "Winslow", "Yarrow",
        "Zephyr", "Ashby", "Brook", "Cove", "Dell", "Fern", "Glen", "Heath", "Isle", "Juniper", "Knoll", "Lark", "Moss", "Nash", "Ridge", "Stone",
    ];

    /// <summary>Invented names in Urdu script for the local-script name.</summary>
    public static readonly IReadOnlyList<string> LocalNames =
    [
        "آزمائشی", "نمونہ", "فرضی", "مثالی", "تجرباتی", "عارضی", "متبادل", "خیالی",
    ];

    /// <summary>The domain of every masked e-mail address (RFC 2606: never delivered).</summary>
    public const string EmailDomain = "example.invalid";

    /// <summary>What a masked free text reads.</summary>
    public const string TextPlaceholder = "[masked]";

    /// <summary>Largest shift of a masked date, in days, either way.</summary>
    public const int MaxDateShiftDays = 180;

    private readonly byte[] _secret;

    public MaskingValues(byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Length < 32)
        {
            throw new ArgumentException("A masking secret has at least 32 bytes.", nameof(secret));
        }

        _secret = secret;
    }

    /// <summary>A new random per-copy secret.</summary>
    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(32);

    /// <summary>A person's name, word by word: each word maps to the same invented word everywhere in the copy ("Ali Khan" and "Ali" agree on "Ali").</summary>
    public string Name(string original)
    {
        ArgumentNullException.ThrowIfNull(original);
        var words = original.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? original : string.Join(' ', words.Select(w => Pick(Names, "name", w.ToLowerInvariant())));
    }

    /// <summary>A name in the local script: one invented word per original word.</summary>
    public string LocalName(string original)
    {
        ArgumentNullException.ThrowIfNull(original);
        var words = original.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? original : string.Join(' ', words.Select(w => Pick(LocalNames, "local", w)));
    }

    /// <summary>An e-mail address at <see cref="EmailDomain"/>, the same for the same address however it was written.</summary>
    public string Email(string original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return "u" + Hex("email", original.Trim().ToLowerInvariant(), 10) + "@" + EmailDomain;
    }

    /// <summary>A user name: an e-mail-shaped one is masked as <see cref="Email"/> (so a user whose name was their address keeps that), any other as user-….</summary>
    public string Username(string original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return original.Contains('@', StringComparison.Ordinal) ? Email(original) : "user-" + Hex("username", original.Trim().ToLowerInvariant(), 8);
    }

    /// <summary>
    /// The same shape with other characters (format-preserving): every digit becomes a digit and every letter a letter of the same case; dashes, spaces and
    /// a leading plus stay. A national identifier, an account or registration number and a phone number keep their length and layout.
    /// </summary>
    public string Shape(string original, string kind = "shape")
    {
        ArgumentNullException.ThrowIfNull(original);
        var stream = Stream(kind, original);
        var b = new StringBuilder(original.Length);
        var i = 0;
        foreach (var ch in original)
        {
            var r = stream[i++ % stream.Length];
            b.Append(ch switch
            {
                >= '0' and <= '9' => (char)('0' + (r % 10)),
                >= 'A' and <= 'Z' => (char)('A' + (r % 26)),
                >= 'a' and <= 'z' => (char)('a' + (r % 26)),
                _ => ch,
            });
        }

        var fake = b.ToString();

        // A fake that came out equal to the original (a short value) is never kept.
        return fake == original && original.Any(char.IsAsciiLetterOrDigit) ? Shape(original + "\u0001", kind)[..original.Length] : fake;
    }

    /// <summary>A phone number: digits replaced, layout kept.</summary>
    public string Phone(string original) => Shape(original, "phone");

    /// <summary>
    /// An IBAN with the same country and bank code (the first eight characters, so bank and file checks keep working), new account characters and the
    /// correct ISO 13616 check digits. A value that is not IBAN-shaped is masked by <see cref="Shape"/>.
    /// </summary>
    public string Iban(string original)
    {
        ArgumentNullException.ThrowIfNull(original);
        var compact = new string([.. original.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant)]);
        if (compact.Length < 12 || !char.IsAsciiLetter(compact[0]) || !char.IsAsciiLetter(compact[1]))
        {
            return Shape(original, "iban");
        }

        var country = compact[..2];
        var bank = compact[4..8];
        var account = Shape(compact[8..], "iban");
        var check = IbanCheckDigits(country, bank + account);
        return country + check + bank + account;
    }

    /// <summary>ISO 13616 check digits of a basic bank account number for a country.</summary>
    public static string IbanCheckDigits(string country, string bban)
    {
        ArgumentNullException.ThrowIfNull(country);
        ArgumentNullException.ThrowIfNull(bban);
        var digits = new StringBuilder();
        foreach (var ch in (bban + country + "00").ToUpperInvariant())
        {
            digits.Append(char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(CultureInfo.InvariantCulture));
        }

        var remainder = (int)(BigInteger.Parse(digits.ToString(), CultureInfo.InvariantCulture) % 97);
        return (98 - remainder).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>True when an IBAN's check digits are right (tests and the scan's sanity check).</summary>
    public static bool IsValidIban(string iban)
    {
        ArgumentNullException.ThrowIfNull(iban);
        var compact = new string([.. iban.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant)]);
        return compact.Length >= 12 && IbanCheckDigits(compact[..2], compact[4..]) == compact[2..4];
    }

    /// <summary>A date moved by up to <see cref="MaxDateShiftDays"/> days either way (never by zero), the same move for the same date.</summary>
    public DateOnly ShiftDate(DateOnly original, string column)
    {
        var r = Stream("date:" + column, original.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var days = (r[0] << 8 | r[1]) % MaxDateShiftDays + 1;
        return original.AddDays((r[2] & 1) == 0 ? days : -days);
    }

    /// <summary>A file name: file-… with the original extension (lower case, at most 10 characters).</summary>
    public string FileName(string original)
    {
        ArgumentNullException.ThrowIfNull(original);
        var extension = Path.GetExtension(original);
        extension = extension.Length is > 1 and <= 11 && extension[1..].All(char.IsAsciiLetterOrDigit) ? extension.ToLowerInvariant() : string.Empty;
        return "file-" + Hex("file", original, 8) + extension;
    }

    /// <summary>A random value nobody knows (a cleared secret where the column may not be empty).</summary>
    public static string RandomSecret() => "masked:" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// An index template filled from the fake plaintext and the row (slice S1.63b): <c>{value}</c>, <c>{value_alnum}</c> (capital letters and digits),
    /// <c>{value_digits}</c>, <c>{value_lower}</c>, <c>{column}</c> and <c>{column:N}</c> (a uuid without dashes, <c>-</c> when empty).
    /// </summary>
    public static string Fill(string template, string value, IReadOnlyDictionary<string, object?> row)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(row);
        var b = new StringBuilder();
        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf('{', i);
            if (open < 0)
            {
                b.Append(template, i, template.Length - i);
                break;
            }

            var close = template.IndexOf('}', open);
            if (close < 0)
            {
                throw new FormatException($"Unclosed token in index template '{template}'.");
            }

            b.Append(template, i, open - i);
            var token = template[(open + 1)..close];
            b.Append(token switch
            {
                "value" => value,
                "value_alnum" => Alnum(value),
                "value_digits" => new string([.. value.Where(char.IsAsciiDigit)]),
                "value_lower" => value.Trim().ToLowerInvariant(),
                _ => Column(token, row),
            });
            i = close + 1;
        }

        return b.ToString();
    }

    /// <summary>Capital letters and digits only.</summary>
    public static string Alnum(string value) => new([.. (value ?? string.Empty).ToUpperInvariant().Where(char.IsAsciiLetterOrDigit)]);

    /// <summary>The last four of the capital letters and digits (the <c>…_last4</c> columns).</summary>
    public static string Last4(string value)
    {
        var alnum = Alnum(value);
        return alnum.Length <= 4 ? alnum : alnum[^4..];
    }

    private static string Column(string token, IReadOnlyDictionary<string, object?> row)
    {
        var colon = token.IndexOf(':', StringComparison.Ordinal);
        var name = colon < 0 ? token : token[..colon];
        if (!row.TryGetValue(name, out var raw))
        {
            throw new FormatException($"The index template names column '{name}', which the rule does not read.");
        }

        if (colon >= 0 && token[(colon + 1)..] == "N")
        {
            return raw is Guid g ? g.ToString("N") : "-";
        }

        return raw switch
        {
            null => string.Empty,
            Guid g => g.ToString("D"),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => raw.ToString() ?? string.Empty,
        };
    }

    private string Pick(IReadOnlyList<string> list, string kind, string original)
    {
        var r = Stream(kind, original);
        return list[(int)(BitConverter.ToUInt32(r, 0) % (uint)list.Count)];
    }

    private string Hex(string kind, string original, int length) => Convert.ToHexStringLower(Stream(kind, original))[..length];

    /// <summary>HMAC-SHA-256 of kind and original with the copy's secret, extended by counter blocks when more bytes are needed.</summary>
    private byte[] Stream(string kind, string original)
    {
        var first = HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(kind + "\n" + original));
        if (original.Length <= first.Length)
        {
            return first;
        }

        var bytes = new List<byte>(first);
        for (var block = 1; bytes.Count < original.Length; block++)
        {
            bytes.AddRange(HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(kind + "\n" + block.ToString(CultureInfo.InvariantCulture) + "\n" + original)));
        }

        return [.. bytes];
    }
}
