using Erp.Hrm.Application.People;
using Erp.Kernel.Contracts.Metadata;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// Kinds of employee and reasons of employment changes (gap part G3, line B17; R-223): the shipped ones of <see cref="EmploymentCatalogue"/> with the customer's own items of the option lists
/// <c>hrm.employee_types</c> and <c>hrm.reasons_&lt;kind&gt;</c>. A shipped code is never switched off (the program decides by some of them); a switched-off own item is not offered and not accepted, but keeps its name.
/// </summary>
internal static class EmploymentKinds
{
    public const string TypeList = "hrm.employee_types";

    public static string ReasonList(string kind) => "hrm.reasons_" + kind;

    /// <summary>The kinds whose reasons a customer adds to; a separation's reasons are the option list of exit reasons (S1.25b).</summary>
    public static IReadOnlyList<string> ReasonKinds { get; } = ["hire", "rehire", .. EmploymentCatalogue.ChangeKinds, "salary_revision"];

    public static Task<IReadOnlyList<CatalogueCode>> TypesAsync(IOptionListReader lists, bool withInactive, CancellationToken ct) =>
        MergedAsync(lists, TypeList, EmploymentCatalogue.Default.EmployeeTypes, withInactive, ct);

    public static async Task<bool> IsTypeAsync(IOptionListReader lists, string? code, CancellationToken ct) =>
        code is not null && (await TypesAsync(lists, false, ct).ConfigureAwait(false)).Any(t => t.Code == code);

    public static async Task<IReadOnlyList<CatalogueCode>> ReasonsAsync(IOptionListReader lists, string kind, bool withInactive, CancellationToken ct)
    {
        var shipped = EmploymentCatalogue.Default.Kinds.FirstOrDefault(k => k.Code == kind)?.Reasons ?? [];
        return ReasonKinds.Contains(kind, StringComparer.Ordinal) ? await MergedAsync(lists, ReasonList(kind), shipped, withInactive, ct).ConfigureAwait(false) : shipped;
    }

    public static async Task<bool> IsReasonAsync(IOptionListReader lists, string kind, string? reason, CancellationToken ct) =>
        reason is not null && (await ReasonsAsync(lists, kind, false, ct).ConfigureAwait(false)).Any(r => r.Code == reason);

    private static Dictionary<string, string> NameOf(OptionItemRecord item)
    {
        var name = new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = item.Label.En ?? item.Code };
        if (item.Label.Ur is { Length: > 0 } urdu)
        {
            name["ur"] = urdu;
        }

        return name;
    }

    private static async Task<IReadOnlyList<CatalogueCode>> MergedAsync(IOptionListReader lists, string list, IReadOnlyList<CatalogueCode> shipped, bool withInactive, CancellationToken ct)
    {
        var own = await lists.ItemsAsync(list, !withInactive, ct).ConfigureAwait(false);
        var known = shipped.Select(s => s.Code).ToHashSet(StringComparer.Ordinal);
        return [.. shipped, .. own.Where(i => !known.Contains(i.Code)).Select(i => new CatalogueCode(i.Code, NameOf(i)))];
    }
}
