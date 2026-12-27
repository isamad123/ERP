using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Assets;

internal sealed partial class AssetService
{
    public async Task<PeopleResult> EntitlementsAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await StaffAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await CompanyAsync(companyId, cancellationToken, Staff).ConfigureAwait(false) is not { } company)
        {
            return Done(Array.Empty<object>());
        }

        var rows = await db.Set<ConsumableEntitlement>().AsNoTracking().Where(e => e.CompanyId == company).OrderBy(e => e.EmployeeType).ThenBy(e => e.AssetTypeId).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(e => new { e.Id, e.AssetTypeId, e.EmployeeType, e.Quantity, e.CycleMonths, e.Status, e.RowVersion }));
    }

    /// <summary>Sets what an employee type is entitled to: a new entitlement, or the change of the existing one (a retired one is switched back on). No number is built in.</summary>
    public async Task<PeopleResult> SetEntitlementAsync(EntitlementWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await CompanyAsync(write.CompanyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false) is not { } company)
        {
            return PeopleResult.NotFound;
        }

        if (write.Ended == true)
        {
            return await EndEntitlementAsync(company, write, cancellationToken).ConfigureAwait(false);
        }

        var type = write.AssetTypeId is { } tid ? await db.Set<AssetType>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid && t.CompanyId == company && t.Status == "active" && t.Kind == "consumable", cancellationToken).ConfigureAwait(false) : null;
        if (type is null)
        {
            return PeopleResult.Invalid(TypeInvalid);
        }

        if (Code(write.EmployeeType) is not { } employeeType || write.Quantity is not > 0 || write.CycleMonths is not (> 0 and <= 120))
        {
            return PeopleResult.Invalid(EntitlementInvalid);
        }

        var quantity = write.Quantity.Value;
        var cycle = write.CycleMonths.Value;

        var now = Now();
        var row = await db.Set<ConsumableEntitlement>().FirstOrDefaultAsync(e => e.CompanyId == company && e.AssetTypeId == type.Id && e.EmployeeType == employeeType, cancellationToken).ConfigureAwait(false);
        if (Stale(write, row))
        {
            return PeopleResult.Conflict(ReadBefore);
        }

        if (row is null)
        {
            row = new ConsumableEntitlement
            {
                Id = Guid.CreateVersion7(now), CompanyId = company, AssetTypeId = type.Id, EmployeeType = employeeType, Quantity = quantity, CycleMonths = cycle, Status = "active",
                RowVersion = 1, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId,
            };
            db.Add(row);
        }
        else
        {
            row.Quantity = quantity;
            row.CycleMonths = cycle;
            row.Status = "active";
            EmploymentApplier.Bump(row, now, actor.UserId);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Done(new { row.Id, row.EmployeeType, row.Quantity, row.CycleMonths, row.RowVersion });
    }

    private const string ReadBefore = "errors.data.concurrency";

    /// <summary>Whether somebody else changed the entitlement since the person read it (S1.99, R-3127); 0 is the word of a person who saw none.</summary>
    private static bool Stale(EntitlementWrite write, ConsumableEntitlement? row) =>
        write.RowVersion is { } read && (read == 0 ? row is { Status: "active" } : row?.RowVersion != read);

    /// <summary>Takes an entitlement back (S1.99, R-3046), also one of a retired type; what was handed out stays recorded. Setting it again switches it on.</summary>
    private async Task<PeopleResult> EndEntitlementAsync(Guid company, EntitlementWrite write, CancellationToken cancellationToken)
    {
        var employeeType = Code(write.EmployeeType);
        var row = await db.Set<ConsumableEntitlement>().FirstOrDefaultAsync(e => e.CompanyId == company && e.AssetTypeId == write.AssetTypeId && e.EmployeeType == employeeType, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (row.Status != "retired")
        {
            if (Stale(write, row))
            {
                return PeopleResult.Conflict(ReadBefore);
            }

            row.Status = "retired";
            EmploymentApplier.Bump(row, Now(), actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return Done(new { row.Id, row.EmployeeType, row.Quantity, row.CycleMonths, row.Status });
    }

    public async Task<PeopleResult> IssueConsumableAsync(ConsumableIssueWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(AssetPermissions.Issue, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = write.EmploymentId is { } eid ? await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == eid && Current.Contains(e.Status), cancellationToken).ConfigureAwait(false) : null;
        if (employment is null || !await MayInAsync(employment.CompanyId, cancellationToken, AssetPermissions.Issue).ConfigureAwait(false))
        {
            return PeopleResult.Invalid(EmploymentInvalid);
        }

        var type = write.AssetTypeId is { } tid ? await db.Set<AssetType>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid && t.CompanyId == employment.CompanyId && t.Status == "active" && t.Kind == "consumable", cancellationToken).ConfigureAwait(false) : null;
        if (type is null)
        {
            return PeopleResult.Invalid(TypeInvalid);
        }

        var entitlement = await db.Set<ConsumableEntitlement>().AsNoTracking().FirstOrDefaultAsync(e => e.CompanyId == employment.CompanyId && e.AssetTypeId == type.Id && e.EmployeeType == employment.EmployeeType && e.Status == "active", cancellationToken).ConfigureAwait(false);
        if (entitlement is null)
        {
            return PeopleResult.Conflict(NoEntitlement);
        }

        var quantity = write.Quantity ?? entitlement.Quantity;
        if (quantity <= 0 || quantity > entitlement.Quantity)
        {
            return PeopleResult.Invalid(QuantityInvalid);
        }

        // A person gets the share of a cycle once, also when two people give it at the same moment (S1.93, R-2859): each waits for the one before and then sees it.
        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var one = $"hrm.consumable_issue:{employment.Id:N}:{type.Id:N}";
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({one}, 0))", cancellationToken).ConfigureAwait(false);
        var last = await db.Set<ConsumableIssue>().AsNoTracking().Where(i => i.EmploymentId == employment.Id && i.AssetTypeId == type.Id).OrderByDescending(i => i.IssuedOn).Select(i => (DateOnly?)i.IssuedOn).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (last is { } l && l.AddMonths(entitlement.CycleMonths) > today)
        {
            return PeopleResult.Conflict(NotDue, new Dictionary<string, object?> { ["nextDue"] = l.AddMonths(entitlement.CycleMonths) });
        }

        var now = Now();
        db.Add(new ConsumableIssue { Id = Guid.CreateVersion7(now), CompanyId = employment.CompanyId, AssetTypeId = type.Id, EmploymentId = employment.Id, Quantity = quantity, IssuedOn = today, IssuedBy = actor.UserId, CreatedAt = now, CreatedBy = actor.UserId });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { employmentId = employment.Id, assetTypeId = type.Id, quantity, issuedOn = today, nextDue = today.AddMonths(entitlement.CycleMonths) });
    }

    public async Task<PeopleResult> ConsumablesOfAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var mine = own?.Id == employmentId && await MayAsync(AssetPermissions.ReadOwn, cancellationToken).ConfigureAwait(false);
        if (!mine && !await StaffAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || (!mine && !await MayInAsync(employment.CompanyId, cancellationToken, Staff).ConfigureAwait(false)))
        {
            return PeopleResult.NotFound;
        }

        var entitlements = await db.Set<ConsumableEntitlement>().AsNoTracking().Where(e => e.CompanyId == employment.CompanyId && e.EmployeeType == employment.EmployeeType && e.Status == "active").ToListAsync(cancellationToken).ConfigureAwait(false);
        var issues = await db.Set<ConsumableIssue>().AsNoTracking().Where(i => i.EmploymentId == employmentId).OrderByDescending(i => i.IssuedOn).ToListAsync(cancellationToken).ConfigureAwait(false);
        var codes = await db.Set<AssetType>().AsNoTracking().Where(t => t.CompanyId == employment.CompanyId).ToDictionaryAsync(t => t.Id, t => t.Code, cancellationToken).ConfigureAwait(false);
        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        return Done(entitlements.Select(e =>
        {
            var last = issues.FirstOrDefault(i => i.AssetTypeId == e.AssetTypeId);
            var due = last is null ? today : last.IssuedOn.AddMonths(e.CycleMonths);
            return new { assetTypeId = e.AssetTypeId, typeCode = codes.GetValueOrDefault(e.AssetTypeId), e.Quantity, e.CycleMonths, lastIssuedOn = last?.IssuedOn, nextDue = due, due = due <= today };
        }));
    }
}
