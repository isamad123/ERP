using System.Text.RegularExpressions;

namespace Erp.Kernel.Infrastructure.Documents;

/// <summary>
/// Who set a legal hold, told by its reason (S1.97, R-2947, R-3089): the product's own holds start with the owner type and <c>:</c> or <c>/</c> (<c>hrm.cases:…</c>, <c>hrm.tasks/…</c>) or are one of two fixed texts;
/// every other reason was typed by a person. A typed reason that looks like one of the product's is kept in quotation marks, so the two never mix. A new hold of the product follows the form or joins <see cref="Fixed"/>.
/// </summary>
internal static partial class HoldReasons
{
    /// <summary>The hold on a month of the change log that was moved to the archive (FR-KRN-AUD-05).</summary>
    public const string AuditArchive = "audit archive (FR-KRN-AUD-05)";

    /// <summary>The reasons of the product that name no owner type.</summary>
    public static readonly string[] Fixed = [DocumentDeliveryService.HoldReason, AuditArchive];

    /// <summary>The form of a module's reason; the same text serves the database (<c>~</c>) and the application.</summary>
    public const string ModuleForm = "^[a-z]+[.][a-z_]+[:/]";

    public static bool IsOfProduct(string? reason) => reason is not null && (Fixed.Contains(reason, StringComparer.Ordinal) || Module().IsMatch(reason));

    /// <summary>The reason a person typed, as it is stored.</summary>
    public static string Typed(string reason)
    {
        var text = reason.Trim();
        return IsOfProduct(text) ? $"\"{text}\"" : text;
    }

    [GeneratedRegex(ModuleForm, RegexOptions.CultureInvariant)]
    private static partial Regex Module();
}
