using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Attendance;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Attendance;
using Erp.Kernel.Contracts.Itg;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Attendance.Location;

/// <summary>
/// The map's points as an export (slice S1.64c Build item 13; FR-HRM-ATT-70, ADM-DAT-04; R-971): export type <c>hrm.location_points</c>. The filter is the map's query
/// (<c>companyId</c>, <c>date</c> or <c>from</c>/<c>to</c>, <c>siteId</c>, <c>unitId</c>, <c>employmentId</c>, <c>precision</c>, <c>purpose</c>), the checks are the map's
/// (the job runs as the person who asked). The coordinates, the grid cell and the distance are restricted columns: visible only to a holder of the evidence permission whose
/// role shows them (coordinates and accuracy as class restricted, cell and distance as class personal; S1.81c, R-1929), and then the export carries a sensitive class, so the export engine asks for a reason and, while <c>itg.export.requires_approval</c> is on, holds it for a second person.
/// </summary>
internal sealed class LocationPointsExportReader(IServiceProvider services) : IExportRowReader
{
    public const string ExportCode = "hrm.location_points";

    private static readonly string[] Exact = ["latitude", "longitude", "accuracyM"];

    private static readonly string[] Restricted = ["latitude", "longitude", "cell", "distanceM", "accuracyM"];

    private static readonly (string Key, string Json)[] Plain =
    [
        ("event_id", "eventId"), ("employment_id", "employmentId"), ("employee_no", "employeeNo"), ("work_date", "workDate"), ("captured_at", "capturedAt"),
        ("direction", "direction"), ("result", "result"), ("at_field_duty", "atFieldDuty"), ("site_id", "siteId"), ("synced_later", "syncedLater"), ("exception_kind", "exceptionKind"), ("exception_status", "exceptionStatus"),
    ];

    public string Code => ExportCode;

    public string ReadPermission => LocationPermissions.MapRead;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var service = services.GetRequiredService<LocationMapService>();
        var evidence = await service.EvidenceAllowedAsync(companyId, cancellationToken).ConfigureAwait(false);
        var exact = await service.ExactAllowedAsync(companyId, cancellationToken).ConfigureAwait(false);
        var columns = new List<(ExportColumn, string)>([.. Plain.Select(c => (new ExportColumn(c.Key, c.Json, null, false), "visible"))]);
        columns.AddRange(Restricted.Select(c => (new ExportColumn(Snake(c), c, "restricted", false), (Exact.Contains(c) ? exact : evidence) ? "visible" : "hidden")));
        return columns;
    }

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (after is not null)
        {
            return new ExportPage([], null, []); // the map's answer is one page of at most LocationMapRules.MaxPoints points
        }

        var filter = query.Filter.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<LocationMapQuery>(query.Filter.GetRawText(), JsonSerializerOptions.Web) ?? new LocationMapQuery(null, null, null, null, null, null, null, null, null)
            : new LocationMapQuery(null, null, null, null, null, null, null, null, null);
        var service = services.GetRequiredService<LocationMapService>();
        var result = await service.ExportAsync(filter, cancellationToken).ConfigureAwait(false);
        if (result.Outcome != PeopleOutcome.Done || result.Body is null)
        {
            // Review S1.64c L2: a refusal of the map's gate (acceptable use, purpose, range) ends the export with its reason, never as an empty file.
            throw new ExportReaderRefusalException(result.Error ?? "errors.access.forbidden");
        }

        var body = JsonSerializer.SerializeToNode(result.Body, JsonSerializerOptions.Web)!.AsObject();
        var rows = new List<JsonObject>();
        var shown = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var point in body["points"]!.AsArray().OfType<JsonObject>())
        {
            var row = new JsonObject();
            foreach (var (_, json) in Plain)
            {
                row[json] = json switch
                {
                    "exceptionKind" => point["exception"]?["kind"]?.DeepClone(),
                    "exceptionStatus" => point["exception"]?["status"]?.DeepClone(),
                    _ => point[json]?.DeepClone(),
                };
            }

            foreach (var json in Restricted)
            {
                if (point[json] is { } value)
                {
                    row[json] = value.DeepClone();
                    shown.Add(Snake(json));
                }
            }

            rows.Add(row);
        }

        return new ExportPage(rows, null, [.. shown]);
    }

    private static string Snake(string name) => string.Concat(name.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
}
