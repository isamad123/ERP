using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Application.Org;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Org;

/// <summary>Fiscal calendars of S1.74c (FR-KRN-ORG-05, R-1705): every write needs <c>manage</c> over the company; the database also guards the status moves.</summary>
public sealed class FiscalCalendarService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller) : IFiscalCalendarService
{
    public const string Calendars = "org.fiscal_calendars";
    public const string Periods = "org.fiscal_periods";
    public const string Pattern = "errors.org.fiscal_pattern";
    public const string Invalid = "errors.org.fiscal_code";
    public const string Duplicate = "errors.org.fiscal_duplicate";
    public const string YearExists = "errors.org.fiscal_year_exists";
    public const string YearOverlap = "errors.org.fiscal_year_overlap";
    public const string YearStart = "errors.org.fiscal_year_start";
    public const string Status = "errors.org.fiscal_status";
    public const string Reason = "errors.org.fiscal_reason";

    public async Task<AccessResult> CreateAsync(FiscalCalendarRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var code = request.Code?.Trim() ?? string.Empty;
        if (!FiscalRules.Patterns.Contains(request.Pattern, StringComparer.Ordinal))
        {
            return AccessResult.Invalid(Pattern);
        }

        if (code.Length is 0 or > 40 || request.Name is null || !request.Name.TryGetValue("en", out var english) || string.IsNullOrWhiteSpace(english)
            || request.StartMonth is < 1 or > 12 || request.AdjustmentPeriods is < 0 or > 4)
        {
            return AccessResult.Invalid(Invalid);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (await GuardAsync(c, tx, request.CompanyId, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var id = Guid.CreateVersion7(now);
        try
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into org.fiscal_calendars (id, company_id, code, name_i18n, pattern, start_month, adjustment_periods, is_active, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4::jsonb, $5, $6, $7, true, $8, $9, $8, $9)
                """, cancellationToken, id, request.CompanyId, code, JsonSerializer.Serialize(request.Name), request.Pattern, request.StartMonth, request.AdjustmentPeriods, now, actor.UserId).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return AccessResult.Conflict(Duplicate);
        }

        await ChangesAsync(c, tx, Calendars, id, request.CompanyId, "create", now,
            [("code", null, code, false), ("pattern", null, request.Pattern, false), ("start_month", null, request.StartMonth, false), ("adjustment_periods", null, request.AdjustmentPeriods, false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    public async Task<AccessResult> GenerateYearAsync(Guid calendarId, FiscalYearRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        Guid company;
        string pattern;
        int startMonth, adjustments;
        // The calendar row is locked: two years generated at once cannot both miss each other's dates.
        await using (var find = IdentityDb.Command(c, tx, "select company_id, pattern, start_month, adjustment_periods from org.fiscal_calendars where id = $1 for update", calendarId))
        await using (var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.NotFound;
            }

            (company, pattern, startMonth, adjustments) = (r.GetGuid(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3));
        }

        if (await GuardAsync(c, tx, company, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (request.FiscalYear is < 1900 or > 2200 || FiscalRules.Generate(pattern, startMonth, adjustments, request.StartsOn, request.FiftyThreeWeeks) is not { } plan)
        {
            return AccessResult.Invalid(YearStart);
        }

        if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from org.fiscal_periods where calendar_id = $1 and fiscal_year = $2)", cancellationToken, calendarId, request.FiscalYear).ConfigureAwait(false))
        {
            return AccessResult.Conflict(YearExists);
        }

        if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from org.fiscal_periods where calendar_id = $1 and not is_adjustment and starts_on <= $3 and ends_on >= $2)",
            cancellationToken, calendarId, plan[0].StartsOn, plan.Where(p => !p.IsAdjustment).Max(p => p.EndsOn)).ConfigureAwait(false))
        {
            return AccessResult.Conflict(YearOverlap);
        }

        foreach (var p in plan)
        {
            var id = Guid.CreateVersion7(now);
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into org.fiscal_periods (id, company_id, calendar_id, fiscal_year, number, is_adjustment, starts_on, ends_on, status, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, 'future', $9, $10, $9, $10)
                """, cancellationToken, id, company, calendarId, request.FiscalYear, p.Number, p.IsAdjustment, p.StartsOn, p.EndsOn, now, actor.UserId).ConfigureAwait(false);
        }

        await ChangesAsync(c, tx, Calendars, calendarId, company, "update", now,
            [("fiscal_year_added", null, request.FiscalYear, false), ("starts_on", null, request.StartsOn, false), ("periods", null, plan.Count, false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(calendarId);
    }

    public async Task<AccessResult> SetStatusAsync(Guid periodId, FiscalPeriodStatusRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RowVersion is null)
        {
            return AccessResult.Invalid(AccessAdministrationService.RowVersionRequired);
        }

        var reason = request.Reason?.Trim();
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        Guid company;
        string status;
        long version;
        await using (var find = IdentityDb.Command(c, tx, "select company_id, status, row_version from org.fiscal_periods where id = $1 for update", periodId))
        await using (var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.NotFound;
            }

            (company, status, version) = (r.GetGuid(0), r.GetString(1), r.GetInt64(2));
        }

        if (await GuardAsync(c, tx, company, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (version != request.RowVersion)
        {
            return AccessResult.Conflict(AccessAdministrationService.ConcurrencyConflict);
        }

        if (!FiscalRules.MayMove(status, request.Status))
        {
            return AccessResult.Invalid(Status);
        }

        var closing = request.Status == "closed";
        if (closing && string.IsNullOrEmpty(reason))
        {
            return AccessResult.Invalid(Reason);
        }

        await IdentityDb.ExecuteAsync(c, tx, """
            update org.fiscal_periods set status = $2, closed_at = $3, closed_by = $4, close_reason = $5, updated_at = $6, updated_by = $7, row_version = row_version + 1 where id = $1
            """, cancellationToken, periodId, request.Status, closing ? now : null, closing ? actor.UserId : null, closing ? reason : null, now, actor.UserId).ConfigureAwait(false);
        await ChangesAsync(c, tx, Periods, periodId, company, "status", now,
            [("status", status, request.Status, false), ("close_reason", null, closing ? reason : null, false)], cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return AccessResult.Done(periodId);
    }

    private Task<int> ChangesAsync(NpgsqlConnection c, NpgsqlTransaction tx, string table, Guid id, Guid company, string action, DateTimeOffset now,
        IEnumerable<(string Field, object? Before, object? After, bool Redacted)> fields, CancellationToken ct) =>
        OrganizationAdministrationService.WriteChangesAsync(c, tx, [OrganizationAdministrationService.Entry(table, id, company, action, now, actor.UserId, fields)], ct);

    private async Task<AccessResult?> GuardAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid company, CancellationToken ct)
    {
        if (!await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from org.companies where id = $1 and not is_deleted)", ct, company).ConfigureAwait(false))
        {
            return AccessResult.NotFound;
        }

        return await caller.CoversCompanyAsync(FiscalCalendarPermissions.Manage, company, ct).ConfigureAwait(false) ? null : AccessResult.Forbidden("errors.access.forbidden");
    }
}
