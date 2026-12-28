using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Itg;

namespace Erp.Kernel.Infrastructure.Itg;

/// <summary>
/// The phone check of what leaves as a file (R-2626; FR-HRM-MSEC-09, MOB-81): an export, a part of the copy of all data, the problem file of an import and the kept copy of a file exchange ask the kernel's
/// gate as the pages that show the same values do. A browser, a job and a host without phones pass untouched.
/// </summary>
internal static class PhoneGate
{
    /// <summary>The key of the refusal, or null when the person may go on. <paramref name="function"/> null: nothing to ask.</summary>
    public static async Task<string?> RefusalAsync(IDeviceSessionGate? gate, string? function, CancellationToken ct) =>
        gate is null || function is null ? null : await gate.CheckAsync(function, ct).ConfigureAwait(false) is { Allowed: false } refused ? refused.ErrorKey : null;

    /// <summary>Whether a refusal is the phone check's own.</summary>
    public static bool IsRefusal(string? key) => key is MobileCodes.ErrorStepUpRequired or MobileCodes.ErrorNotTrusted;

    /// <summary>Whether a list holds pay: it says so, or one of its columns has the class <c>salary</c>, by the design or by the customer, chosen for the file or not; the customer's own fields travel in one column.</summary>
    public static async Task<bool> HoldsPayAsync(IExportRowReader reader, Guid? company, CancellationToken ct) =>
        reader.HoldsPay || (await reader.ColumnsAsync(company, ct).ConfigureAwait(false)).Any(c => c.Column.FieldClass == "salary")
        || FieldClassOverlay.Current?.GivesPayToOwnField(reader.Code) == true;
}
