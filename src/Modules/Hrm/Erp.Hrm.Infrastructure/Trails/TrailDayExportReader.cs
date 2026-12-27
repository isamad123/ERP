using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Trails;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// One person's trail of one day as a file (slice S1.81b, R-1943): export type <c>hrm.trail_day</c>, filter <c>employmentId</c>, <c>date</c> and <c>case</c>, the reason the file is needed, which
/// becomes the purpose in the access log. The checks are those of HR's own look, as the person who asked, when the file is made. The product always holds it for a second person
/// (<see cref="IAlwaysHeldExport"/>), whatever the company's export settings are, and the coordinates are of a sensitive class, so the file is always watermarked and never scheduled.
/// </summary>
internal sealed class TrailDayExportReader(IServiceProvider services) : IExportRowReader, IAlwaysHeldExport
{
    private static readonly (string Key, string Json, bool Position)[] Columns =
    [
        ("employee_no", "employeeNo", false), ("session_id", "sessionId", false), ("captured_at", "capturedAt", false), ("latitude", "latitude", true), ("longitude", "longitude", true),
        ("accuracy_m", "accuracyM", true), ("mock", "mock", false), ("device_risk", "deviceRisk", false),
    ];

    public string Code => TrailNames.ExportCode;

    public string ReadPermission => TrailPermissions.Read;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    public string? Refusal(JsonElement query)
    {
        var day = Query(query);
        return day.EmploymentId is null ? TrailErrors.EmploymentRequired
            : day.Date is null ? TrailErrors.DateRequired
            : string.IsNullOrWhiteSpace(day.Purpose) ? TrailErrors.CaseRequired
            : null;
    }

    /// <summary>R-2152: the second person reads whose trail, of which day and for which case; the employee by number, as on every approval of a trail.</summary>
    public async Task<IReadOnlyList<HeldChangeDetail>> DescribeAsync(JsonElement query, CancellationToken cancellationToken)
    {
        var day = Query(query);
        var number = await services.GetRequiredService<HrmDbContext>().Set<Employment>().AsNoTracking().Where(e => e.Id == day.EmploymentId).Select(e => e.EmployeeNo).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return
        [
            new("hrm.trail.detail.export_employee", "text", Text: number ?? day.EmploymentId?.ToString("D") ?? "-"),
            new("hrm.trail.detail.export_day", "date", Date: day.Date),
            new("hrm.trail.detail.export_case", "text", Text: day.Purpose ?? "-"),
        ];
    }

    public async Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        var may = await services.GetRequiredService<TrailViews>().PositionsShownAsync(companyId, cancellationToken).ConfigureAwait(false);
        return [.. Columns.Select(c => (new ExportColumn(c.Key, c.Json, c.Position ? "restricted" : null, false), !c.Position || may ? "visible" : "hidden"))];
    }

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (after is not null)
        {
            return new ExportPage([], null, []); // one day of one person is one page
        }

        if (Refusal(query.Filter) is { } missing)
        {
            throw new ExportReaderRefusalException(missing);
        }

        var result = await services.GetRequiredService<TrailViews>().ExportAsync(Query(query.Filter), cancellationToken).ConfigureAwait(false);
        if (result.Outcome != PeopleOutcome.Done || result.Body is null)
        {
            throw new ExportReaderRefusalException(result.Error ?? result.FieldErrors?.Values.First()[0] ?? "errors.access.forbidden"); // never an empty file
        }

        var body = JsonSerializer.SerializeToNode(result.Body, JsonSerializerOptions.Web)!.AsObject();
        List<JsonObject> rows =
        [
            .. from session in body["sessions"]!.AsArray().OfType<JsonObject>()
               from point in session["points"]!.AsArray().OfType<JsonObject>()
               select new JsonObject(Columns.Select(c => KeyValuePair.Create(c.Json, (c.Json switch { "employeeNo" => body, "sessionId" => session, _ => point })[c.Json]?.DeepClone()))),
        ];
        return new ExportPage(rows, null, rows.Count == 0 ? [] : [.. Columns.Where(c => c.Position).Select(c => c.Key)]);
    }

    private static TrailDayQuery Query(JsonElement filter)
    {
        if (filter.ValueKind != JsonValueKind.Object)
        {
            return new TrailDayQuery(null, null, null);
        }

        var person = Text(filter, "employmentId");
        var day = Text(filter, "date");
        return new TrailDayQuery(Guid.TryParse(person, out var id) ? id : null, TrailSwitch.TryDay(day, out var date) ? date : null, Text(filter, "case"));
    }

    private static string? Text(JsonElement filter, string name) => filter.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
