using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;

namespace Erp.Hrm.Infrastructure.Payroll.TieOut;

/// <summary>
/// The tie-out of a month as a file (slice S1.83f, R-2388): a row for each line and book, with the line's difference and word on each. The export engine asks as the person who wanted the file, so the
/// page's permission, company and every-payslip rule apply again; without them the file is empty.
/// </summary>
internal sealed class PayTieOutExportReader(PayTieOutService service, HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope) : IExportRowReader
{
    private const string Salary = "salary";

    public string Code => TieOutCodes.ExportType;

    public string ReadPermission => PayslipPermissions.ReportsRead;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>([.. new (string Name, string? Class)[]
        {
            ("line", null), ("key", null), ("currencyCode", null), ("unit", null), ("source", null), ("amount", Salary), ("heldBack", Salary), ("difference", Salary), ("status", null), ("places", null),
        }.Select(c => (new ExportColumn(c.Name, c.Name, c.Class, false), "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var empty = new ExportPage(new List<JsonObject>(), null, []);
        if (query.Filter.ValueKind != JsonValueKind.Object || !query.Filter.TryGetProperty("companyId", out var c) || !Guid.TryParse(c.GetString(), out var company)
            || !query.Filter.TryGetProperty("month", out var m) || TieOutCodes.Month(m.GetString()) is not { } month
            || !await permissions.HasPermissionAsync(PayslipPermissions.ReportsRead, cancellationToken).ConfigureAwait(false)
            || !await scope.AllowsAsync(new PayRun { CompanyId = company }, PayRunAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false)
            || !await service.SeesEverythingAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return empty;
        }

        // A few dozen rows: made once, answered whole (a month has a line for each component and leave type).
        var made = await service.MakeAsync(company, month, "export", cancellationToken).ConfigureAwait(false);
        var rows = made.Lines.SelectMany(l => l.Figures.Select(f => new JsonObject
        {
            ["line"] = l.Code, ["key"] = l.Key, ["currencyCode"] = l.Currency, ["unit"] = l.Unit, ["source"] = f.Source, ["amount"] = f.Amount, ["heldBack"] = l.HeldBack, ["difference"] = l.Difference,
            ["status"] = l.Status,
            ["places"] = l.PlaceKind == "total" ? null : string.Join("; ", l.Places.Select(p => string.Create(CultureInfo.InvariantCulture, $"{made.Labels.GetValueOrDefault(p.Id)} {p.Difference}"))),
        })).ToList();
        return new ExportPage(rows, null, rows.Count > 0 ? ["amount", "heldBack", "difference"] : []);
    }
}
