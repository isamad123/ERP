using System.Globalization;
using System.Text.Json.Nodes;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Reports;

/// <summary>
/// What a report's file says in words where the page does (G35, R-3941; FR-HRM-RPT-05, FR-HRM-LVE-10, FR-ADM-DAT-04): the name of a department, branch or place where the row has its identifier, and a moment in the company's
/// own time, whose zone the heading names. It works on the rows the report has already answered for this person, after the data scope and the field rules, and only puts a word in the place of a value: it adds no row and no
/// column. The readers of the attendance, leave, task and recruitment reports call it; a new report column that holds an identifier or a moment is added to <see cref="ReportFileColumns"/> (a unit test reads the row classes).
/// </summary>
internal sealed class ReportFiles(HrmDbContext db, IOrgStructure org, EmploymentApplier applier)
{
    /// <summary>The columns of a file, those that hold a moment with the time zone their heading names.</summary>
    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> HeadedAsync(IReadOnlyList<(ExportColumn Column, string Access)> columns, Guid? companyId, CancellationToken cancellationToken)
    {
        if (!columns.Any(c => ReportFileColumns.Moments.Contains(c.Column.JsonName)))
        {
            return columns;
        }

        var zone = (await ZoneAsync(companyId, cancellationToken).ConfigureAwait(false)).Id;
        return [.. columns.Select(c => ReportFileColumns.Moments.Contains(c.Column.JsonName) ? (c.Column with { TimeZone = zone }, c.Access) : c)];
    }

    /// <summary>The rows of a page as the file shows them. A record that is no longer there leaves the cell empty, as the page names it "not assigned".</summary>
    public async Task ShapeAsync(IReadOnlyList<JsonObject> rows, Guid? companyId, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return;
        }

        var zone = await ZoneAsync(companyId, cancellationToken).ConfigureAwait(false);
        var names = new Dictionary<(OrgRecordKind Kind, Guid Id), OrgRecord>();
        foreach (var kind in ReportFileColumns.Records.Values.Distinct())
        {
            var ids = rows.SelectMany(r => ReportFileColumns.Records.Where(k => k.Value == kind).SelectMany(k => IdsOf(r[k.Key]))).Distinct().ToList();
            if (ids.Count > 0)
            {
                foreach (var record in await org.FindAsync(kind, ids, cancellationToken).ConfigureAwait(false))
                {
                    names[(kind, record.Id)] = record;
                }
            }
        }

        var requisitions = await RequisitionsAsync(rows, cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        {
            foreach (var key in row.Select(p => p.Key).ToList())
            {
                if (ReportFileColumns.Records.TryGetValue(key, out var kind))
                {
                    row[key] = row[key] is JsonArray list
                        ? new JsonArray([.. IdsOf(list).Select(id => NameOf(names.GetValueOrDefault((kind, id)))).OfType<JsonNode>()])
                        : IdsOf(row[key]).Select(id => NameOf(names.GetValueOrDefault((kind, id)))).FirstOrDefault();
                }
                else if (ReportFileColumns.Moments.Contains(key) && MomentOf(row[key]) is { } moment)
                {
                    row[key] = TimeZoneInfo.ConvertTime(moment, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                }
                else if (key == "requisitionId")
                {
                    row[key] = IdsOf(row[key]).Select(id => requisitions.GetValueOrDefault(id)).FirstOrDefault();
                }
            }
        }
    }

    /// <summary>The zone of the company the file is made for: every time in one file is in the zone its heading names, also when the file holds rows of other companies.</summary>
    private async Task<TimeZoneInfo> ZoneAsync(Guid? companyId, CancellationToken ct) => await applier.ZoneAsync(companyId ?? Guid.Empty, ct).ConfigureAwait(false);

    /// <summary>The numbers of the requisitions a recruitment report answers by identifier; the rows are those of requisitions this person sees.</summary>
    private async Task<Dictionary<Guid, string?>> RequisitionsAsync(IReadOnlyList<JsonObject> rows, CancellationToken ct)
    {
        var ids = rows.SelectMany(r => IdsOf(r["requisitionId"])).Distinct().ToList();
        return ids.Count == 0 ? [] : await db.Set<Requisition>().AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => (string?)r.RequisitionNo, ct).ConfigureAwait(false);
    }

    /// <summary>The names of a record in every language it has, so the file shows the one of the reader; its code when it has none.</summary>
    private static JsonNode? NameOf(OrgRecord? record)
    {
        if (record is null)
        {
            return null;
        }

        var written = record.Name.Where(n => !string.IsNullOrWhiteSpace(n.Value)).ToList();
        return written.Count == 0 ? JsonValue.Create(record.Code) : new JsonObject(written.Select(n => KeyValuePair.Create(n.Key, (JsonNode?)JsonValue.Create(n.Value))));
    }

    private static IEnumerable<Guid> IdsOf(JsonNode? value) => value switch
    {
        JsonArray list => list.SelectMany(IdsOf),
        JsonValue one when one.TryGetValue<Guid>(out var id) => [id],
        JsonValue one when one.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) => [id],
        _ => [],
    };

    private static DateTimeOffset? MomentOf(JsonNode? value) => value is not JsonValue one ? null
        : one.TryGetValue<DateTimeOffset>(out var moment) ? moment
        : one.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var read) ? read : null;
}

/// <summary>The report columns a file shows in words (G35, R-3941): those that hold the identifier of an organization record, and those that hold a moment.</summary>
public static class ReportFileColumns
{
    /// <summary>The columns that name an organization record by its identifier (one, or a list of them).</summary>
    public static IReadOnlyDictionary<string, OrgRecordKind> Records { get; } = new Dictionary<string, OrgRecordKind>(StringComparer.Ordinal)
    {
        ["orgUnitId"] = OrgRecordKind.OrgUnit,
        ["unitId"] = OrgRecordKind.OrgUnit,
        ["branchId"] = OrgRecordKind.Branch,
        ["locationId"] = OrgRecordKind.Location,
        ["dutyLocationIds"] = OrgRecordKind.Location,
    };

    /// <summary>The columns that hold a moment.</summary>
    public static IReadOnlySet<string> Moments { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "firstIn", "lastOut", "eventAt", "receivedAt", "lastSeenAt", "lastSyncAt", "syncCursorAt", "createdAt", "updatedAt", "requestedAt", "decidedAt", "dueAt", "capturedAt", "approvedAt", "firstHireAt", "lastHireAt",
    };
}
