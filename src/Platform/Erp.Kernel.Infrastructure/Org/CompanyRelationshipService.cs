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

/// <summary>
/// The ownership links of S1.74c (FR-KRN-ORG-07, R-1706). Both companies must be covered by the caller's <c>manage</c> grant. Writes are taken one at a time
/// (an advisory lock), so two links that would form a cycle cannot both pass the check; the database keeps one parent per company and day.
/// </summary>
public sealed class CompanyRelationshipService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller) : ICompanyRelationshipService
{
    public const string Table = "org.company_relationships";
    public const string Cycle = "errors.org.relationship_cycle";
    public const string Overlap = "errors.org.relationship_overlap";
    public const string Percent = "errors.org.relationship_percent";
    public const string Same = "errors.org.relationship_same";

    public async Task<AccessResult> CreateAsync(CompanyRelationshipRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ParentCompanyId == request.SubsidiaryCompanyId)
        {
            return AccessResult.Invalid(Same);
        }

        if (!ValidPercent(request.OwnershipPercent))
        {
            return AccessResult.Invalid(Percent);
        }

        if (request.ValidTo is { } to && to <= request.ValidFrom)
        {
            return AccessResult.Invalid(OrganizationAdministrationService.DatesInvalid);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(c, tx, cancellationToken).ConfigureAwait(false);
            if (await GuardAsync(c, tx, request.ParentCompanyId, request.SubsidiaryCompanyId, cancellationToken).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            if (await WouldCycleAsync(c, tx, request.ParentCompanyId, request.SubsidiaryCompanyId, request.ValidFrom, request.ValidTo, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.Invalid(Cycle);
            }

            var id = Guid.CreateVersion7(now);
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into org.company_relationships (id, parent_company_id, subsidiary_company_id, ownership_percent, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $7, $8)
                """, cancellationToken, id, request.ParentCompanyId, request.SubsidiaryCompanyId, request.OwnershipPercent, request.ValidFrom, request.ValidTo, now, actor.UserId).ConfigureAwait(false);
            await OrganizationAdministrationService.WriteChangesAsync(c, tx, [OrganizationAdministrationService.Entry(Table, id, request.ParentCompanyId, "create", now, actor.UserId,
                [("parent_company_id", null, request.ParentCompanyId, false), ("subsidiary_company_id", null, request.SubsidiaryCompanyId, false),
                 ("ownership_percent", null, request.OwnershipPercent, false), ("valid_from", null, request.ValidFrom, false), ("valid_to", null, request.ValidTo, false)])], cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(id);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ExclusionViolation)
        {
            return AccessResult.Conflict(Overlap);
        }
    }

    public async Task<AccessResult> ChangeAsync(Guid id, CompanyRelationshipChange request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RowVersion is null)
        {
            return AccessResult.Invalid(AccessAdministrationService.RowVersionRequired);
        }

        if (request.OwnershipPercent is { } given && !ValidPercent(given))
        {
            return AccessResult.Invalid(Percent);
        }

        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LockAsync(c, tx, cancellationToken).ConfigureAwait(false);
            Guid parent, subsidiary;
            decimal percent;
            DateOnly from;
            DateOnly? end;
            long version;
            await using (var find = IdentityDb.Command(c, tx, "select parent_company_id, subsidiary_company_id, ownership_percent, valid_from, valid_to, row_version from org.company_relationships where id = $1 for update", id))
            await using (var r = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return AccessResult.NotFound;
                }

                (parent, subsidiary, percent) = (r.GetGuid(0), r.GetGuid(1), r.GetDecimal(2));
                from = r.GetFieldValue<DateOnly>(3);
                end = r.IsDBNull(4) ? null : r.GetFieldValue<DateOnly>(4);
                version = r.GetInt64(5);
            }

            if (await GuardAsync(c, tx, parent, subsidiary, cancellationToken).ConfigureAwait(false) is { } refused)
            {
                return refused;
            }

            if (version != request.RowVersion)
            {
                return AccessResult.Conflict(AccessAdministrationService.ConcurrencyConflict);
            }

            var newPercent = request.OwnershipPercent ?? percent;
            var newEnd = request.ValidTo ?? end;
            if (newEnd is { } to && to <= from)
            {
                return AccessResult.Invalid(OrganizationAdministrationService.DatesInvalid);
            }

            // A later end widens the period the link applies, which can close a cycle with links made since.
            if (newEnd != end && await WouldCycleAsync(c, tx, parent, subsidiary, from, newEnd, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.Invalid(Cycle);
            }

            var changes = new List<(string Field, object? Before, object? After, bool Redacted)>();
            if (newPercent != percent)
            {
                changes.Add(("ownership_percent", percent, newPercent, false));
            }

            if (newEnd != end)
            {
                changes.Add(("valid_to", end, newEnd, false));
            }

            if (changes.Count > 0)
            {
                await IdentityDb.ExecuteAsync(c, tx, "update org.company_relationships set ownership_percent = $2, valid_to = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1",
                    cancellationToken, id, newPercent, newEnd, now, actor.UserId).ConfigureAwait(false);
                await OrganizationAdministrationService.WriteChangesAsync(c, tx, [OrganizationAdministrationService.Entry(Table, id, parent, "update", now, actor.UserId, changes)], cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(id);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ExclusionViolation)
        {
            return AccessResult.Conflict(Overlap);
        }
    }

    private static bool ValidPercent(decimal value) => value > 0 && value <= 100 && decimal.Round(value, 4) == value;

    private static Task<int> LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct) =>
        IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('org.company_relationships'))", ct);

    /// <summary>404 when a company does not exist here, 403 when the caller's grant does not cover both.</summary>
    private async Task<AccessResult?> GuardAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid parent, Guid subsidiary, CancellationToken ct)
    {
        foreach (var company in new[] { parent, subsidiary })
        {
            if (!await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from org.companies where id = $1 and not is_deleted)", ct, company).ConfigureAwait(false))
            {
                return AccessResult.NotFound;
            }

            if (!await caller.CoversCompanyAsync(CompanyRelationshipPermissions.Manage, company, ct).ConfigureAwait(false))
            {
                return AccessResult.Forbidden("errors.access.forbidden");
            }
        }

        return null;
    }

    /// <summary>Whether the subsidiary already owns, directly or further up, the parent on any day of the new period. The stored links are acyclic, so the walk ends.</summary>
    private static Task<bool> WouldCycleAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid parent, Guid subsidiary, DateOnly from, DateOnly? to, CancellationToken ct) =>
        IdentityDb.ScalarAsync<bool>(c, tx, """
            with recursive up(company, period) as (
                select r.parent_company_id, daterange(r.valid_from, r.valid_to, '[)') * daterange($3, $4::date, '[)')
                from org.company_relationships r
                where r.subsidiary_company_id = $1 and daterange(r.valid_from, r.valid_to, '[)') && daterange($3, $4::date, '[)')
                union all
                select r.parent_company_id, daterange(r.valid_from, r.valid_to, '[)') * up.period
                from org.company_relationships r join up on r.subsidiary_company_id = up.company
                where daterange(r.valid_from, r.valid_to, '[)') && up.period)
            select exists (select 1 from up where company = $2)
            """, ct, parent, subsidiary, from, to)!;
}
