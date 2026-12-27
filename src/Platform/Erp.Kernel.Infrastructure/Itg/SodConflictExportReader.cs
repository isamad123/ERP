using System.Globalization;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.Kernel.Infrastructure.Itg;

/// <summary>
/// The segregation-of-duties conflict report as an exportable list (slice S1.63c Build item 14, FR-ADM-ROL-08): the same lines as <c>GET /api/iam/sod/conflicts</c>,
/// worked out on the export's day; read permission <see cref="SodPermissions.Read"/>. Names and roles only, never a value of the people's records.
/// </summary>
public sealed class SodConflictExportReader(ITenantConnectionProvider tenant, IClock clock, ICallerAccess caller) : IExportRowReader
{
    public const string Source = "iam.sod_conflicts";

    private static readonly ExportColumn[] Columns =
    [
        new("display_name", "displayName", null, false), new("username", "username", null, false), new("user_status", "userStatus", null, false),
        new("rule_code", "ruleCode", null, false), new("rule_name", "ruleName", null, false), new("severity", "severity", null, false),
        new("left", "left", null, false), new("left_role", "leftRole", null, false), new("right", "right", null, false), new("right_role", "rightRole", null, false),
        new("company_id", "companyId", null, false), new("acknowledged_at", "acknowledgedAt", null, false), new("acknowledged_note", "acknowledgedNote", null, false),
    ];

    public string Code => Source;

    public string ReadPermission => SodPermissions.Read;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>([.. Columns.Select(c => (c, "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var lines = await AccessAdministrationService.InCoveredAsync(caller, SodPermissions.Read,
            await AccessAdministrationService.ConflictReportAsync(c, null, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        var start = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : 0;
        var take = Math.Clamp(limit, 1, 500);
        var rows = lines.Skip(start).Take(take).Select(l => new JsonObject
        {
            ["displayName"] = l.DisplayName,
            ["username"] = l.Username,
            ["userStatus"] = l.UserStatus,
            ["ruleCode"] = l.RuleCode,
            ["ruleName"] = l.RuleName.TryGetValue("en", out var en) ? en : l.RuleCode,
            ["severity"] = l.Severity,
            ["left"] = l.Left,
            ["leftRole"] = l.LeftRole,
            ["right"] = l.Right,
            ["rightRole"] = l.RightRole,
            ["companyId"] = l.CompanyId?.ToString(),
            ["acknowledgedAt"] = l.AcknowledgedAt?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["acknowledgedNote"] = l.AcknowledgedNote,
        }).ToList();
        var next = start + take < lines.Count ? (start + take).ToString(CultureInfo.InvariantCulture) : null;
        return new ExportPage(rows, next, []);
    }
}
