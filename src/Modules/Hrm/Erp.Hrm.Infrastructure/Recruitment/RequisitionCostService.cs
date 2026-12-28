using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The costs of hiring typed per requisition (slice S1.66d item 21; FR-HRM-REC-14; R-1324): no cost source exists, so cost per hire is made only from what a recruiter or HR types here (an
/// agency fee, advertising and the like, a kind the customer names). An amount is in the company's own currency, never negative, with at most four decimals. Typing needs
/// <c>hrm.requisition_costs.manage</c>; reading needs <c>hrm.recruitment_reports.read</c>; both also need the requisition within the caller's read scope.
/// </summary>
internal sealed class RequisitionCostService(HrmDbContext db, IClock clock, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope) : IRequisitionCostService
{
    public const string KindInvalid = "errors.hrm.requisition.cost_kind_invalid";
    public const string AmountInvalid = "errors.hrm.requisition.cost_amount_invalid";
    public const string CurrencyNotCompany = "errors.hrm.requisition.cost_currency_not_company";
    public const string NotNumbered = "errors.hrm.requisition.cost_not_approved";
    public const int MaxCosts = 200;
    private const decimal Largest = 1_000_000_000_000m;

    private static readonly string[] Numbered = [RecruitmentCodes.Approved, RecruitmentCodes.Open, RecruitmentCodes.Filled, RecruitmentCodes.Closed];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid requisitionId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RecruitmentReportsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var requisition = await db.Set<Requisition>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == requisitionId, cancellationToken).ConfigureAwait(false);
        if (requisition is null || !await scope.AllowsActionAsync(requisition, RequisitionAccess.Scope, RecruitmentPermissions.RecruitmentReportsRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var rows = await db.Set<RequisitionCost>().AsNoTracking().Where(c => c.RequisitionId == requisitionId).OrderBy(c => c.IncurredOn).ThenBy(c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            requisitionId,
            items = rows.Select(c => new { id = c.Id, kind = c.Kind, amount = c.Amount.ToString("0.####", CultureInfo.InvariantCulture), currencyCode = c.CurrencyCode, incurredOn = c.IncurredOn, note = c.Note, rowVersion = c.RowVersion }),
            totals = rows.GroupBy(c => c.CurrencyCode).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new { currencyCode = g.Key, amount = g.Sum(c => c.Amount).ToString("0.####", CultureInfo.InvariantCulture) }),
        });
    }

    public async Task<PeopleResult> AddAsync(Guid requisitionId, RequisitionCostWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionCostsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var requisition = await db.Set<Requisition>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == requisitionId, cancellationToken).ConfigureAwait(false);
        if (requisition is null || !await scope.AllowsActionAsync(requisition, RequisitionAccess.Scope, RecruitmentPermissions.RequisitionCostsManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!Numbered.Contains(requisition.Status))
        {
            return PeopleResult.Conflict(NotNumbered);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var kind = write.Kind?.Trim();
        if (string.IsNullOrEmpty(kind) || kind.Length > 40 || kind.Any(char.IsControl))
        {
            errors["kind"] = [KindInvalid];
        }

        decimal amount = 0;
        if (!decimal.TryParse(write.Amount?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount) || amount < 0 || amount > Largest || decimal.Round(amount, 4) != amount)
        {
            errors["amount"] = [AmountInvalid];
        }

        var baseCode = (await db.Database.SqlQuery<string>($"select base_currency_code::text as \"Value\" from org.companies where id = {requisition.CompanyId}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault()?.Trim();
        var currency = string.IsNullOrWhiteSpace(write.CurrencyCode) ? baseCode : write.CurrencyCode.Trim(); // none given: the company's own currency
        if (baseCode is null || !string.Equals(currency, baseCode, StringComparison.Ordinal))
        {
            errors["currencyCode"] = [CurrencyNotCompany];
        }

        if (write.IncurredOn is null)
        {
            errors["incurredOn"] = [RecruitmentErrors.Required];
        }

        var note = write.Note?.Trim();
        if (note is { Length: > OfferRules.ReasonLength })
        {
            errors["note"] = [RecruitmentErrors.TooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.requisitions where id = {requisitionId} for update", cancellationToken).ConfigureAwait(false);
        if (await db.Set<RequisitionCost>().CountAsync(c => c.RequisitionId == requisitionId, cancellationToken).ConfigureAwait(false) >= MaxCosts)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [RecruitmentErrors.Invalid] });
        }

        var row = new RequisitionCost
        {
            Id = Guid.CreateVersion7(now), RequisitionId = requisitionId, Kind = kind!, Amount = amount, CurrencyCode = currency!, IncurredOn = write.IncurredOn!.Value, Note = string.IsNullOrEmpty(note) ? null : note,
            CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, requisitionId, kind = row.Kind, amount = row.Amount.ToString("0.####", CultureInfo.InvariantCulture), currencyCode = row.CurrencyCode, incurredOn = row.IncurredOn, note = row.Note, rowVersion = row.RowVersion });
    }

    public async Task<PeopleResult> RemoveAsync(Guid requisitionId, Guid costId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionCostsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var requisition = await db.Set<Requisition>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == requisitionId, cancellationToken).ConfigureAwait(false);
        if (requisition is null || !await scope.AllowsActionAsync(requisition, RequisitionAccess.Scope, RecruitmentPermissions.RequisitionCostsManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var row = await db.Set<RequisitionCost>().FirstOrDefaultAsync(c => c.Id == costId && c.RequisitionId == requisitionId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        db.Remove(row); // the change log keeps the cost and who removed it
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.NoContent);
    }
}
