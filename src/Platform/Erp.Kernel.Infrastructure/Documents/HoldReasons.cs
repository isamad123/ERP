using System.Text.RegularExpressions;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>
/// Who set a legal hold, told by its reason (S1.97, R-2947, R-3089, R-3094): the product's own holds start with the owner type and <c>:</c> or <c>/</c> (<c>hrm.cases:…</c>, <c>hrm.tasks/…</c>) or are one of two fixed
/// texts; every other reason was typed by a person. A typed reason that looks like one of the product's is kept in quotation marks, so the two never mix. A new hold of the product follows the form or joins <see cref="Fixed"/>.
/// <para>A file can be under both (FR-HRM-TFA-63: a dispute keeps a file longer than the product would): the person's words stand first, then <see cref="Beside"/> and the product's reason. Each goes by itself; the file is
/// free when neither is left.</para>
/// </summary>
internal static partial class HoldReasons
{
    /// <summary>The hold on a month of the change log that was moved to the archive (FR-KRN-AUD-05).</summary>
    public const string AuditArchive = "audit archive (FR-KRN-AUD-05)";

    /// <summary>The reasons of the product that name no owner type.</summary>
    public static readonly string[] Fixed = [DocumentDeliveryService.HoldReason, AuditArchive];

    /// <summary>The form of a module's reason; the same text serves the database (<c>~</c>) and the application.</summary>
    public const string ModuleForm = "^[a-z]+[.][a-z_]+[:/]";

    /// <summary>Stands between a person's words and the product's reason; never kept from what a person typed.</summary>
    public const char Beside = '\u241E';

    /// <summary>The two parts of a stored reason; either may be missing.</summary>
    public static (string? Person, string? Product) Parts(string? reason)
    {
        if (reason is null)
        {
            return (null, null);
        }

        var at = reason.IndexOf(Beside, StringComparison.Ordinal);
        if (at >= 0)
        {
            return (reason[..at].TrimEnd(), reason[(at + 1)..].TrimStart());
        }

        return IsOfProduct(reason) ? (null, reason) : (reason, null);
    }

    /// <summary>The stored reason of the two parts, or null when neither is left.</summary>
    public static string? Join(string? person, string? product) => person is null ? product : product is null ? person : $"{person} {Beside} {product}";

    /// <summary>The reason as a reader sees it: the person's words where there are any.</summary>
    public static string? Shown(string? reason)
    {
        var (person, product) = Parts(reason);
        return person ?? product;
    }

    /// <summary>The reason a person typed, as it is stored.</summary>
    public static string Typed(string reason)
    {
        var text = reason.Replace(Beside, ' ').Trim();
        return IsOfProduct(text) ? $"\"{text}\"" : text;
    }

    private static bool IsOfProduct(string reason) => Fixed.Contains(reason, StringComparer.Ordinal) || Module().IsMatch(reason);

    [GeneratedRegex(ModuleForm, RegexOptions.CultureInvariant)]
    private static partial Regex Module();
}
