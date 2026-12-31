using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Contracts.Security;
using Erp.Kernel.Contracts.Access;

namespace Erp.Kernel.Contracts.Itg;

/// <summary>Permissions of the export centre (slice S1.16b, FR-ADM-DAT-04). Every export also needs the read permission of what it exports.</summary>
public static class ExportPermissions
{
    /// <summary>Start exports of lists the person may read, and see and download one's own exports.</summary>
    public const string Run = "itg.exports.run";

    /// <summary>Approve or refuse an export held for a second person (FR-KRN-IAM-14).</summary>
    public const string Approve = "itg.exports.approve";

    public static IReadOnlyList<PermissionDefinition> All { get; } =
    [
        new(Run, "itg", "permissions.itg.exports.run", false),
        new(Approve, "itg", "permissions.itg.exports.approve", false),
    ];
}

/// <summary>Job code and held-change kind of the export engine.</summary>
public static class ExportCodes
{
    public const string RunJob = "kernel.export_run";
    public const string ExpireJob = "kernel.export_expire";
    public const string HeldKind = "itg.export.run";
    public const string OwnerType = "itg.export_jobs";
}

/// <summary>
/// What a list export reads: the list's own filters as the list endpoint takes them (JSON object of its query string), the
/// search text and the sort key. The same values give the same rows as the list.
/// </summary>
public sealed record ExportQuery(JsonElement Filter, string? Search, string? Sort)
{
    /// <summary>The company the file is made for (G35, R-3941, additive): a reader whose file shows times shows them in the zone of this company, the one <see cref="ExportColumn.TimeZone"/> names. It limits no row.</summary>
    public Guid? CompanyId { get; init; }
}

/// <summary>One column of an exportable list: its field key, its name in the list's JSON answer and its field class (salary, personal, restricted) or null.</summary>
public sealed record ExportColumn(string Key, string JsonName, string? FieldClass, bool IsCustom)
{
    /// <summary>The time zone the values of this column are written in (G35, R-3941, additive); the file names it in the heading. Null for a column that holds no moment, or whose moments are in UTC as before.</summary>
    public string? TimeZone { get; init; }
}

/// <summary>A page of an export: rows shaped for the caller (hidden fields left out, masked fields masked), the cursor of the next page and the sensitive field keys shown unmasked.</summary>
public sealed record ExportPage(IReadOnlyList<JsonObject> Rows, string? Next, IReadOnlyList<string> SensitiveShown);

/// <summary>
/// A module reader's refusal of an export (slice S1.64c, review L2, R-989): thrown by <see cref="IExportRowReader.ReadPageAsync"/> when the person who asked may not have the
/// rows (for example a gate they have not passed); the export ends <c>failed</c> with <see cref="ErrorKey"/>, a localization key, never as an empty file. Additive.
/// </summary>
public sealed class ExportReaderRefusalException(string errorKey) : Exception(errorKey)
{
    public string ErrorKey { get; } = errorKey;
}

/// <summary>
/// Marks a reader whose exports always wait for a second person, whatever the customer's export settings say (slice S1.81b, R-1943, additive): the export engine holds each one, and a
/// scheduled report refuses the type, as it refuses every definition that needs approval.
/// </summary>
public interface IAlwaysHeldExport
{
    /// <summary>The localization key of what is missing from the request, or null: asked before the export is held, so nobody is asked to approve one that can only fail.</summary>
    string? Refusal(JsonElement query);

    /// <summary>
    /// What the second person has to know to judge the export: whose data, which time, what for (review S1.81b M3, additive). Shown on the approval page beside the list, the format and the
    /// columns; labels are localization keys.
    /// </summary>
    Task<IReadOnlyList<HeldChangeDetail>> DescribeAsync(JsonElement query, CancellationToken cancellationToken);
}

/// <summary>
/// Reads one list for an export (slice S1.16b). The generator emits one per generated table, nested in its endpoints class so it
/// uses the list endpoint's own filter, sort, search, data scope and field security; a module adds hand-written readers for lists
/// it builds itself. The caller is whoever the host's access services say (the export job runs as the person who asked).
/// </summary>
public interface IExportRowReader
{
    /// <summary>The list's code: the table (<c>hrm.employees</c>) or a hand-written list's own code.</summary>
    string Code { get; }

    /// <summary>The permission that lets the caller read this list.</summary>
    string ReadPermission { get; }

    /// <summary>The columns of the list with the access the caller has to each (<c>hidden</c>, <c>masked</c>, <c>visible</c>) for the company.</summary>
    Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the filter <c>companyId</c> limits the rows to one company (S1.74d4, R-2570, additive). A list may show a company and not know the filter: it then drops it without a word, so whoever sends a list
    /// out for one company asks here first.
    /// </summary>
    bool LimitsToCompany => false;

    /// <summary>Whether the list shows the table named by <see cref="Code"/>, row by row (the generated lists), and not a report a module builds (S1.74d4, R-2573, additive).</summary>
    bool IsTable => false;

    /// <summary>JSON names of columns that <see cref="ColumnsAsync"/> describes and the rows never carry (sealed values): they would be empty in every file (S1.74d4, additive).</summary>
    IReadOnlyCollection<string> NeverReturned => [];

    /// <summary>
    /// JSON names of the columns of a report that name the person of a row (X3, R-3902, additive). A file somebody asks for holds them, with the reason; a file that is made by itself (a report schedule, a file exchange)
    /// leaves them out, because nobody gives a reason there.
    /// </summary>
    IReadOnlyCollection<string> PersonNames => [];

    /// <summary>
    /// Whether the list holds pay: a salary, a net, a deduction, a tax, or what a payslip states (R-2626). A phone is then asked for the payslip function before such an export starts and before its
    /// file is handed out; a browser never. No default on purpose: every list has to say it. A list with a column of the class <c>salary</c> is asked in any case.
    /// </summary>
    bool HoldsPay { get; }

    /// <summary>One page of at most <paramref name="limit"/> rows after the cursor <paramref name="after"/> (null: the first page; a page's <c>Next</c> is the cursor of the following one).</summary>
    Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken);
}
