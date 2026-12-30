using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Funds;

/// <summary>
/// Company-level funds (slice S1.54 part d, gap G10; CR-126 S1.54d detail b; FR-HRM-PAY-20, -21, FR-XM-05, FR-XM-32; D-43). The company's finance enters, per company and
/// financial year, the base of a fund (the kind its <c>company_fund</c> policy allows, the figure, where it comes from and the proof) as a draft
/// (<see cref="CompanyFundPermissions.Manage"/>). Nothing is worked out until a second person approves it (<see cref="CompanyFundPermissions.Approve"/>, never the one who entered
/// the base): the approval reads the policy version in force on the year's last day and the tables of its table date, and records the liability, the shares by region, the
/// eligible-worker list and the distribution with every step. An approved year can be worked out again (worker data changed) or sent back to draft. The lock raises the
/// accounting event through the kernel posting stub in the same transaction (one liability fact per region; never a ledger table) and freezes the year; a locked year is
/// corrected only by its reversal (the event voided, or reversed when already exported) and a new year. No employee is ever charged. Worker wages and shares are salary
/// class (GHR-06); answers that show them are in the access log.
/// </summary>
internal sealed class CompanyFundService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ICallerAccess caller,
    IRecordFiles files,
    ISensitiveAccessLog accessLog,
    IOrgStructure org,
    IAccountingEvents accounting,
    IJournalExports journals) : ICompanyFundService
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ reads

    public async Task<PeopleResult> ListAsync(Guid? companyId, string? status, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(CompanyFundPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = db.Set<CompanyContribution>().AsNoTracking().AsQueryable();
        if (companyId is { } c)
        {
            query = query.Where(x => x.CompanyId == c);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(x => x.Status == status);
        }

        query = await scope.ApplyAsync(query, CompanyContributionAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var rows = await query.OrderByDescending(x => x.PeriodEnd).ThenBy(x => x.FundCode).Take(500).ToListAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(View).ToList() });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (await ReadableAsync(id, ct).ConfigureAwait(false) is not { } row)
        {
            return await permissions.HasPermissionAsync(CompanyFundPermissions.Read, ct).ConfigureAwait(false) ? PeopleResult.NotFound : PeopleResult.Forbidden();
        }

        return new PeopleResult(PeopleOutcome.Done, Body: await DetailAsync(row, ct).ConfigureAwait(false));
    }

    public async Task<PeopleResult> WorkersAsync(Guid id, bool eligibleOnly, int page, int pageSize, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(CompanyFundPermissions.WorkersRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await ReadableAsync(id, ct).ConfigureAwait(false) is not { } row
            || !await scope.AllowsActionAsync(row, CompanyContributionAccess.Scope, CompanyFundPermissions.WorkersRead, Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var size = Math.Clamp(pageSize, 1, 200);
        var (items, total, _) = await WorkerRowsAsync(row, eligibleOnly, (Math.Max(1, page) - 1) * size, size, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { total, page = Math.Max(1, page), pageSize = size, items });
    }

    /// <summary>The worker list of a year as rows (screen and export): wages and shares only with the salary class of the worker table; the access log records a page that shows them.</summary>
    internal async Task<(List<JsonObject> Items, int Total, bool Amounts)> WorkerRowsAsync(CompanyContribution row, bool eligibleOnly, int offset, int limit, CancellationToken ct)
    {
        var map = await fields.ForAsync(CompanyContributionWorkerAccess.Fields, "read", row.CompanyId, ct).ConfigureAwait(false);
        var amounts = map.Of("wages") >= FieldAccessLevel.ReadOnly;
        var query = db.Set<CompanyContributionWorker>().AsNoTracking().Where(w => w.ContributionId == row.Id);
        if (eligibleOnly)
        {
            query = query.Where(w => w.Eligible);
        }

        query = await scope.ApplyAsync(query, CompanyContributionWorkerAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var total = await query.CountAsync(ct).ConfigureAwait(false);
        var workers = await (from w in query
                             join e in db.Set<Employment>().AsNoTracking() on w.EmploymentId equals e.Id
                             orderby e.EmployeeNo, w.Id
                             select new { w, e.EmployeeNo }).Skip(offset).Take(limit).ToListAsync(ct).ConfigureAwait(false);
        if (amounts && workers.Count > 0)
        {
            await accessLog.RecordAsync(CompanyContributionWorkerAccess.Fields.Resource, null, ["wages", "share_amount"], "view", workers.Count, ct).ConfigureAwait(false);
        }

        return ([.. workers.Select(x => new JsonObject
        {
            ["employmentId"] = x.w.EmploymentId,
            ["employeeNo"] = x.EmployeeNo,
            ["fundCode"] = row.FundCode,
            ["periodStart"] = row.PeriodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["periodEnd"] = row.PeriodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["region"] = x.w.RegionCode,
            ["serviceDays"] = x.w.ServiceDays,
            ["eligible"] = x.w.Eligible,
            ["reason"] = x.w.Reason,
            ["wages"] = amounts ? Money(x.w.Wages) : null,
            ["share"] = amounts && x.w.ShareAmount is { } s ? Money(s) : null,
            ["currencyCode"] = row.CurrencyCode,
        })], total, amounts);
    }

    public async Task<PeopleResult> PayableAsync(Guid? companyId, DateOnly? endFrom, DateOnly? endTo, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(CompanyFundPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items = await PayableRowsAsync(companyId, endFrom, endTo, ct).ConfigureAwait(false) });
    }

    /// <summary>The payable report: approved and locked years with their liability by region, what is distributed and what is not (screen and export).</summary>
    internal async Task<List<JsonObject>> PayableRowsAsync(Guid? companyId, DateOnly? endFrom, DateOnly? endTo, CancellationToken ct)
    {
        var query = db.Set<CompanyContribution>().AsNoTracking().Where(x => x.Status == CompanyFundRules.Approved || x.Status == CompanyFundRules.Locked);
        if (companyId is { } c)
        {
            query = query.Where(x => x.CompanyId == c);
        }

        if (endFrom is { } f)
        {
            query = query.Where(x => x.PeriodEnd >= f);
        }

        if (endTo is { } t)
        {
            query = query.Where(x => x.PeriodEnd <= t);
        }

        query = await scope.ApplyAsync(query, CompanyContributionAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var rows = await query.OrderBy(x => x.PeriodEnd).ThenBy(x => x.FundCode).Take(2000).ToListAsync(ct).ConfigureAwait(false);
        var ids = rows.Select(r => r.Id).ToList();
        var shares = await db.Set<CompanyContributionShare>().AsNoTracking().Where(s => ids.Contains(s.ContributionId)).ToListAsync(ct).ConfigureAwait(false);
        var answer = new List<JsonObject>();
        foreach (var r in rows)
        {
            var mine = shares.Where(s => s.ContributionId == r.Id).OrderBy(s => s.RegionCode, StringComparer.Ordinal).ToList();
            foreach (var (region, amount) in mine.Count == 0 ? [(null, r.Liability ?? 0m)] : mine.Select(s => ((string?)s.RegionCode, s.Amount)))
            {
                answer.Add(new JsonObject
                {
                    ["id"] = r.Id,
                    ["companyId"] = r.CompanyId,
                    ["fundCode"] = r.FundCode,
                    ["periodStart"] = r.PeriodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["periodEnd"] = r.PeriodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["status"] = r.Status,
                    ["region"] = region,
                    ["amount"] = Money(amount),
                    ["liability"] = r.Liability is { } l ? Money(l) : null,
                    ["distributed"] = r.Distributed is { } d ? Money(d) : null,
                    ["undistributed"] = r.Undistributed is { } u ? Money(u) : null,
                    ["currencyCode"] = r.CurrencyCode,
                });
            }
        }

        return answer;
    }

    // ------------------------------------------------------------------ the base

    public async Task<PeopleResult> CreateAsync(CompanyFundInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(CompanyFundPermissions.Manage, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (input.CompanyId is not { } company)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        if (!await caller.CoversCompanyAsync(CompanyFundPermissions.Manage, company, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (checkedInput, problem) = await CheckInputAsync(company, input, ct).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        return await InTransactionAsync(company, async () =>
        {
            var c = checkedInput!;
            if (await db.Set<CompanyContribution>().AnyAsync(x => x.CompanyId == company && x.FundCode == c.FundCode && x.PeriodStart == c.Start
                    && x.Status != CompanyFundRules.Cancelled && x.Status != CompanyFundRules.Reversed, ct).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(CompanyFundRules.Exists);
            }

            var now = clock.UtcNow;
            var row = new CompanyContribution
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = company,
                FundCode = c.FundCode,
                PeriodStart = c.Start,
                PeriodEnd = c.End,
                BaseKind = c.BaseKind,
                BaseAmount = c.Amount,
                CurrencyCode = c.Currency,
                BaseSource = c.Source,
                FileIds = [.. c.Files],
                EnteredBy = actor.UserId,
                Status = CompanyFundRules.Draft,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: await DetailAsync(row, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ChangeAsync(Guid id, CompanyFundInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (await WritableAsync(id, CompanyFundPermissions.Manage, ct).ConfigureAwait(false) is not { } peek)
        {
            return await DeniedAsync(id, CompanyFundPermissions.Manage, ct).ConfigureAwait(false);
        }

        var (checkedInput, problem) = await CheckInputAsync(peek.CompanyId, input with { CompanyId = peek.CompanyId }, ct).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        return await InTransactionAsync(peek.CompanyId, async () =>
        {
            var row = await db.Set<CompanyContribution>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row.Status != CompanyFundRules.Draft)
            {
                return PeopleResult.Conflict(CompanyFundRules.NotDraft);
            }

            if (input.RowVersion is { } version && version != row.RowVersion)
            {
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            var c = checkedInput!;
            var now = clock.UtcNow;
            row.FundCode = c.FundCode;
            row.PeriodStart = c.Start;
            row.PeriodEnd = c.End;
            row.BaseKind = c.BaseKind;
            row.BaseAmount = c.Amount;
            row.CurrencyCode = c.Currency;
            row.BaseSource = c.Source;
            row.FileIds = [.. c.Files];
            row.EnteredBy = actor.UserId;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await DetailAsync(row, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ approval, recalculation, lock, reversal

    public Task<PeopleResult> ApproveAsync(Guid id, CancellationToken cancellationToken) => WorkOutAsync(id, CompanyFundRules.Draft, cancellationToken);

    public Task<PeopleResult> RecalculateAsync(Guid id, CancellationToken cancellationToken) => WorkOutAsync(id, CompanyFundRules.Approved, cancellationToken);

    private async Task<PeopleResult> WorkOutAsync(Guid id, string from, CancellationToken ct)
    {
        if (await WritableAsync(id, CompanyFundPermissions.Approve, ct).ConfigureAwait(false) is not { } peek)
        {
            return await DeniedAsync(id, CompanyFundPermissions.Approve, ct).ConfigureAwait(false);
        }

        // Nobody approves (or works out again) a base they entered (FR-XM-32).
        if (await OwnEmployment.SameAsync(db, peek.EnteredBy, actor.UserId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(CompanyFundRules.OwnBase);
        }

        return await InTransactionAsync(peek.CompanyId, async () =>
        {
            var row = await db.Set<CompanyContribution>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row.Status != from)
            {
                return PeopleResult.Conflict(from == CompanyFundRules.Draft ? CompanyFundRules.NotDraft : CompanyFundRules.NotApproved);
            }

            var (outcome, versionId) = await CalculateAsync(row, ct).ConfigureAwait(false);
            if (outcome.Problem is { } problem)
            {
                return PeopleResult.Conflict(problem, new Dictionary<string, object?> { ["steps"] = outcome.Steps });
            }

            var now = clock.UtcNow;
            if (from == CompanyFundRules.Approved)
            {
                // Worked out again: the earlier lines go while the year is still approved (database rule), then the new ones are written.
                await db.Set<CompanyContributionShare>().Where(s => s.ContributionId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.Set<CompanyContributionWorker>().Where(w => w.ContributionId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }
            else
            {
                row.ApprovedBy = actor.UserId;
                row.ApprovedAt = now;
            }

            row.Status = CompanyFundRules.Approved;
            row.PolicyVersionId = versionId;
            row.Rate = outcome.Rate;
            row.Liability = outcome.Liability;
            row.Distributed = outcome.Distributed;
            row.Undistributed = outcome.Undistributed;
            row.EligibleWorkers = outcome.People.Count(p => p.Eligible);
            row.Calculation = JsonSerializer.SerializeToDocument(new { steps = outcome.Steps });
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            foreach (var share in outcome.Shares)
            {
                db.Add(new CompanyContributionShare
                {
                    Id = Guid.CreateVersion7(now), CompanyId = row.CompanyId, ContributionId = row.Id, RegionCode = share.Region, Share = share.Share, Amount = share.Amount,
                    CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                });
            }

            foreach (var person in outcome.People)
            {
                db.Add(new CompanyContributionWorker
                {
                    Id = Guid.CreateVersion7(now), CompanyId = row.CompanyId, ContributionId = row.Id, EmploymentId = person.EmploymentId, RegionCode = person.Region,
                    ServiceDays = person.ServiceDays, Wages = person.Wages, Eligible = person.Eligible, Reason = person.Reason, ShareAmount = person.Share,
                    CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
                });
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await DetailAsync(row, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ReturnAsync(Guid id, CompanyFundReason input, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var permission = await permissions.HasPermissionAsync(CompanyFundPermissions.Approve, ct).ConfigureAwait(false) ? CompanyFundPermissions.Approve : CompanyFundPermissions.Manage;
        if (await WritableAsync(id, permission, ct).ConfigureAwait(false) is not { } peek)
        {
            return await DeniedAsync(id, permission, ct).ConfigureAwait(false);
        }

        return await InTransactionAsync(peek.CompanyId, async () =>
        {
            var row = await db.Set<CompanyContribution>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row.Status != CompanyFundRules.Approved)
            {
                return PeopleResult.Conflict(CompanyFundRules.NotApproved);
            }

            await db.Set<CompanyContributionShare>().Where(s => s.ContributionId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await db.Set<CompanyContributionWorker>().Where(w => w.ContributionId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            var now = clock.UtcNow;
            row.Status = CompanyFundRules.Draft;
            row.ApprovedBy = null;
            row.ApprovedAt = null;
            row.PolicyVersionId = null;
            row.Rate = null;
            row.Liability = null;
            row.Distributed = null;
            row.Undistributed = null;
            row.EligibleWorkers = null;
            row.Calculation = null;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await DetailAsync(row, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> LockAsync(Guid id, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (await WritableAsync(id, CompanyFundPermissions.Approve, ct).ConfigureAwait(false) is not { } peek)
        {
            return await DeniedAsync(id, CompanyFundPermissions.Approve, ct).ConfigureAwait(false);
        }

        return await InTransactionAsync(peek.CompanyId, async () =>
        {
            var row = await db.Set<CompanyContribution>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row.Status != CompanyFundRules.Approved)
            {
                return PeopleResult.Conflict(CompanyFundRules.NotApproved);
            }

            // The accounting event of the posting stub (D-43): one liability fact per region (or one without a region), in this transaction. A nil liability raises none.
            var shares = await db.Set<CompanyContributionShare>().AsNoTracking().Where(s => s.ContributionId == id).OrderBy(s => s.RegionCode).ToListAsync(ct).ConfigureAwait(false);
            var facts = Facts(row, shares);
            var now = clock.UtcNow;
            if (facts.Count > 0)
            {
                var result = await accounting.RaiseAsync(new AccountingEventRequest(row.CompanyId, JournalCodesHrm.SourceModule, CompanyFundRules.SourceType, row.Id, Reference(row), row.PeriodEnd,
                    row.CurrencyCode, facts, actor.UserId), db.Database.GetDbConnection(), db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
                row.AccountingEventId = result.EventId;
            }

            row.Status = CompanyFundRules.Locked;
            row.LockedBy = actor.UserId;
            row.LockedAt = now;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await DetailAsync(row, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ReverseAsync(Guid id, CompanyFundReason input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (await WritableAsync(id, CompanyFundPermissions.Approve, ct).ConfigureAwait(false) is not { } peek)
        {
            return await DeniedAsync(id, CompanyFundPermissions.Approve, ct).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Length > 1000)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [CompanyFundRules.ReasonRequired] });
        }

        // Whether the event already went out in a journal file (read before the transaction: the export is committed work).
        var events = peek.AccountingEventId is null ? [] : await journals.EventsOfAsync(peek.CompanyId, JournalCodesHrm.SourceModule, peek.Id, ct).ConfigureAwait(false);
        var exported = events.Count > 0 && events[0].ExportId is not null;
        return await InTransactionAsync(peek.CompanyId, async () =>
        {
            var row = await db.Set<CompanyContribution>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row.Status != CompanyFundRules.Locked)
            {
                return PeopleResult.Conflict(CompanyFundRules.NotLocked);
            }

            if (row.AccountingEventId is not null)
            {
                // Not yet exported: the next version has no facts, so it never goes out. Exported: the next version negates the facts and goes out in the next export (FR-XM-05).
                var shares = await db.Set<CompanyContributionShare>().AsNoTracking().Where(s => s.ContributionId == id).OrderBy(s => s.RegionCode).ToListAsync(ct).ConfigureAwait(false);
                IReadOnlyList<JournalFact> facts = exported ? [.. Facts(row, shares).Select(f => f with { Amount = -f.Amount })] : [];
                await accounting.RaiseAsync(new AccountingEventRequest(row.CompanyId, JournalCodesHrm.SourceModule, CompanyFundRules.SourceType, row.Id, (exported ? "REV-" : string.Empty) + Reference(row),
                    row.PeriodEnd, row.CurrencyCode, facts, actor.UserId), db.Database.GetDbConnection(), db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
            }

            var now = clock.UtcNow;
            row.Status = CompanyFundRules.Reversed;
            row.ReversedBy = actor.UserId;
            row.ReversedAt = now;
            row.ReverseReason = input.Reason.Trim();
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await DetailAsync(row, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CancelAsync(Guid id, CompanyFundReason input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        var permission = await permissions.HasPermissionAsync(CompanyFundPermissions.Manage, ct).ConfigureAwait(false) ? CompanyFundPermissions.Manage : CompanyFundPermissions.Approve;
        if (await WritableAsync(id, permission, ct).ConfigureAwait(false) is not { } peek)
        {
            return await DeniedAsync(id, permission, ct).ConfigureAwait(false);
        }

        return await InTransactionAsync(peek.CompanyId, async () =>
        {
            var row = await db.Set<CompanyContribution>().FirstAsync(x => x.Id == id, ct).ConfigureAwait(false);
            if (row.Status is not (CompanyFundRules.Draft or CompanyFundRules.Approved))
            {
                return PeopleResult.Conflict(CompanyFundRules.NotDraft);
            }

            if (row.Status == CompanyFundRules.Approved)
            {
                await db.Set<CompanyContributionShare>().Where(s => s.ContributionId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await db.Set<CompanyContributionWorker>().Where(w => w.ContributionId == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            }

            var now = clock.UtcNow;
            row.Status = CompanyFundRules.Cancelled;
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await DetailAsync(row, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the calculation

    /// <summary>Reads the policy version in force on the year's last day, its tables (the version of its table date, the company's own first) and the people of the year, and works the year out.</summary>
    private async Task<(CompanyFundOutcome Outcome, Guid? VersionId)> CalculateAsync(CompanyContribution row, CancellationToken ct)
    {
        var version = await (from p in db.Set<Policy>().AsNoTracking()
                             join v in db.Set<PolicyVersion>().AsNoTracking() on p.Id equals v.PolicyId
                             where p.CompanyId == row.CompanyId && p.PolicyType == CompanyFundPolicy.PolicyType && p.Code == row.FundCode && v.Status != "draft"
                                   && v.ValidFrom <= row.PeriodEnd && (v.ValidTo == null || v.ValidTo > row.PeriodEnd)
                             orderby v.ValidFrom descending
                             select new { v.Id, v.Parameters }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (version is null)
        {
            return (new CompanyFundOutcome(CompanyFundRules.NoPolicy, null, null, [], [], null, null, [$"no company_fund policy {row.FundCode} in force on {row.PeriodEnd:yyyy-MM-dd}"]), null);
        }

        CompanyFundPolicy policy;
        try
        {
            policy = CompanyFundRules.Read(version.Parameters.RootElement);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return (new CompanyFundOutcome(CompanyFundRules.PolicyInvalid, null, null, [], [], null, null, [$"policy {row.FundCode} version {version.Id}"]), version.Id);
        }

        var tableDay = policy.TableDate == CompanyFundPolicy.PeriodStart ? row.PeriodStart : row.PeriodEnd;
        var tables = new Dictionary<string, SnapshotTable>(StringComparer.Ordinal);
        foreach (var code in policy.TableCodes())
        {
            if (await StatutoryTableReader.InForceAsync(db, row.CompanyId, code, tableDay, ct).ConfigureAwait(false) is { } table)
            {
                if (table.Currency is { } c && c != row.CurrencyCode)
                {
                    return (new CompanyFundOutcome(CompanyFundRules.CurrencyMismatch, null, null, [], [], null, null, [$"{code}: {c}, fund {row.CurrencyCode}"]), version.Id);
                }

                tables[code] = table.Table;
            }
        }

        var people = policy.Workers is { } workers ? await PeopleAsync(row, workers, ct).ConfigureAwait(false) : [];
        var outcome = CompanyFundRules.Calculate(policy, row.FundCode, row.BaseAmount, tables, people);
        return (outcome with { Steps = [$"policy {row.FundCode} version {version.Id}, tables in force on {tableDay:yyyy-MM-dd}", .. outcome.Steps] }, version.Id);
    }

    /// <summary>
    /// Everyone employed in the company on a day of the year: days inside the year, the wage of the year (lines of final regular results of periods ending inside it, of
    /// components carrying a wage flag on that period's last day: earnings and reimbursements added, deductions taken off), the periods paid, the work location's region and
    /// whether the rule matched, all on the person's last day in the year.
    /// </summary>
    private async Task<List<CompanyFundPerson>> PeopleAsync(CompanyContribution row, CompanyFundWorkers workers, CancellationToken ct)
    {
        var employments = await db.Set<Employment>().AsNoTracking()
            .Where(e => e.CompanyId == row.CompanyId && e.JoiningDate <= row.PeriodEnd && (e.SeparationDate == null || e.SeparationDate >= row.PeriodStart) && e.Status != "cancelled")
            .ToListAsync(ct).ConfigureAwait(false);
        var ids = employments.Select(e => e.Id).ToList();
        var assignments = ids.Count == 0 ? [] : await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => ids.Contains(a.EmploymentId) && a.ValidFrom <= row.PeriodEnd && (a.ValidTo == null || a.ValidTo > row.PeriodStart)).ToListAsync(ct).ConfigureAwait(false);
        var locations = assignments.Where(a => a.LocationId is not null).Select(a => a.LocationId!.Value).Distinct().ToList();
        var regions = locations.Count == 0 ? new Dictionary<Guid, string>() : await org.RegionsAsync(locations, ct).ConfigureAwait(false);

        PolicyRule? rule = null;
        IReadOnlyDictionary<Guid, IReadOnlySet<Guid>> subtrees = new Dictionary<Guid, IReadOnlySet<Guid>>();
        if (workers.Rule is { } json)
        {
            (rule, _) = PolicyRules.Parse(json, PolicyRules.Attributes);
            var roots = rule is null ? [] : PolicyRules.SubtreeRoots(rule).Distinct().ToList();
            if (roots.Count > 0)
            {
                subtrees = await org.SubtreesAsync(roots, row.PeriodEnd, ct).ConfigureAwait(false);
            }
        }

        // The wage of the year from final regular results (a reversed result paid nothing).
        var lines = ids.Count == 0 ? [] : await (from r in db.Set<PayResult>().AsNoTracking()
                                                 join run in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run.Id
                                                 join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                                                 join l in db.Set<PayResultLine>().AsNoTracking() on r.Id equals l.ResultId
                                                 join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                                                 where ids.Contains(r.EmploymentId) && Final.Contains(run.Status) && run.Kind == PayRunKinds.Regular
                                                       && p.EndDate >= row.PeriodStart && p.EndDate <= row.PeriodEnd && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id)
                                                 select new { r.EmploymentId, ResultId = r.Id, p.EndDate, l.ComponentId, c.Kind, l.Amount }).ToListAsync(ct).ConfigureAwait(false);
        var componentIds = lines.Select(l => l.ComponentId).Distinct().ToList();
        var versions = componentIds.Count == 0 ? [] : await db.Set<PayComponentVersion>().AsNoTracking().Where(v => componentIds.Contains(v.ComponentId))
            .Select(v => new { v.ComponentId, v.ValidFrom, v.ValidTo, v.StatutoryFlags }).ToListAsync(ct).ConfigureAwait(false);
        bool Flagged(Guid component, DateOnly day) =>
            versions.Where(v => v.ComponentId == component && v.ValidFrom <= day && (v.ValidTo == null || v.ValidTo > day)).OrderByDescending(v => v.ValidFrom)
                .Select(v => v.StatutoryFlags.RootElement.ValueKind == JsonValueKind.Object
                    && workers.WageFlags.Any(f => v.StatutoryFlags.RootElement.TryGetProperty(f, out var on) && on.ValueKind == JsonValueKind.True)).FirstOrDefault();

        var people = new List<CompanyFundPerson>();
        foreach (var e in employments)
        {
            var first = e.JoiningDate > row.PeriodStart ? e.JoiningDate : row.PeriodStart;
            var last = e.SeparationDate is { } sep && sep < row.PeriodEnd ? sep : row.PeriodEnd;
            if (last < first)
            {
                continue;
            }

            var days = last.DayNumber - first.DayNumber + 1;
            var at = assignments.Where(a => a.EmploymentId == e.Id && a.ValidFrom <= last && (a.ValidTo == null || a.ValidTo > last)).OrderByDescending(a => a.ValidFrom).FirstOrDefault();
            var region = at?.LocationId is { } loc && regions.TryGetValue(loc, out var r) && !string.IsNullOrWhiteSpace(r) ? r : null;
            var met = rule is null || PolicyRules.Evaluate(rule, new PolicyAttributes(e.Id, e.CompanyId, e.EmployeeType, e.Status, at is not null, at?.OrgUnitId, at?.BranchId, at?.LocationId,
                at?.GradeId, e.Custom.RootElement.Clone(), null), subtrees).Met;
            var mine = lines.Where(l => l.EmploymentId == e.Id).ToList();
            var wages = mine.Where(l => Flagged(l.ComponentId, l.EndDate))
                .Sum(l => (l.Kind is "earning" or "reimbursement" ? 1m : l.Kind == "deduction" ? -1m : 0m) * l.Amount);
            people.Add(new CompanyFundPerson(e.Id, region, days, wages, mine.Select(l => l.ResultId).Distinct().Count(), met));
        }

        return people;
    }

    // ------------------------------------------------------------------ parts

    private sealed record CheckedInput(string FundCode, DateOnly Start, DateOnly End, string BaseKind, decimal Amount, string Currency, string Source, List<Guid> Files);

    /// <summary>The entry's checks: the fund has a company_fund policy in force on the year's last day; the kind is one of its base kinds; the figure fits money; the proof is clean and current.</summary>
    private async Task<(CheckedInput? Input, PeopleResult? Problem)> CheckInputAsync(Guid company, CompanyFundInput input, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var fund = input.FundCode?.Trim();
        if (string.IsNullOrEmpty(fund) || fund.Length > 40)
        {
            errors["fundCode"] = ["errors.data.required"];
        }

        if (input.PeriodStart is not { } start || input.PeriodEnd is not { } end || end < start || end.DayNumber - start.DayNumber > 400)
        {
            errors["periodEnd"] = [CompanyFundRules.PeriodInvalid];
            start = default;
            end = default;
        }

        if (input.BaseAmount is not { } amount || decimal.Round(amount, 4) != amount || Math.Abs(amount) > 999_999_999_999_999m)
        {
            errors["baseAmount"] = [CompanyFundRules.AmountInvalid];
            amount = 0m;
        }

        var currency = input.CurrencyCode?.Trim();
        if (currency is null || currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper))
        {
            errors["currencyCode"] = [CompanyFundRules.CurrencyInvalid];
        }

        var source = input.BaseSource?.Trim();
        if (string.IsNullOrEmpty(source) || source.Length > 500)
        {
            errors["baseSource"] = [CompanyFundRules.SourceRequired];
        }

        var fileIds = (input.FileIds ?? []).Distinct().ToList();
        if (fileIds.Count == 0)
        {
            errors["fileIds"] = [CompanyFundRules.ProofRequired];
        }
        else
        {
            var current = await files.CurrentDetailsAsync(CompanyFundRules.OwnerType, company, null, ct).ConfigureAwait(false);
            if (fileIds.Any(id => !current.Any(f => f.Id == id && f.Status == FileStatuses.Clean)))
            {
                errors["fileIds"] = [CompanyFundRules.ProofUnknown];
            }
        }

        if (errors.Count > 0)
        {
            return (null, PeopleResult.Fields(errors));
        }

        var parameters = await (from p in db.Set<Policy>().AsNoTracking()
                                join v in db.Set<PolicyVersion>().AsNoTracking() on p.Id equals v.PolicyId
                                where p.CompanyId == company && p.PolicyType == CompanyFundPolicy.PolicyType && p.Code == fund && v.Status != "draft"
                                      && v.ValidFrom <= end && (v.ValidTo == null || v.ValidTo > end)
                                orderby v.ValidFrom descending
                                select v.Parameters).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (parameters is null)
        {
            return (null, PeopleResult.Conflict(CompanyFundRules.NoPolicy));
        }

        var kinds = parameters.RootElement.TryGetProperty("baseKinds", out var k) && k.ValueKind == JsonValueKind.Array ? k.EnumerateArray().Select(x => x.GetString()).ToList() : [];
        var kind = input.BaseKind?.Trim();
        if (kind is null || !kinds.Contains(kind))
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["baseKind"] = [CompanyFundRules.BaseKindInvalid] }));
        }

        return (new CheckedInput(fund!, start, end, kind, amount, currency!, source!, fileIds), null);
    }

    private static List<JournalFact> Facts(CompanyContribution row, List<CompanyContributionShare> shares) =>
        row.Liability is not { } liability || liability == 0m
            ? []
            : shares.Count == 0
                ? [new JournalFact("liability", row.FundCode, null, null, liability, Reference(row))]
                : [.. shares.Where(s => s.Amount != 0m).Select(s => new JournalFact("liability", row.FundCode, s.RegionCode, null, s.Amount, Reference(row) + " " + s.RegionCode))];

    private static string Reference(CompanyContribution row) =>
        string.Create(CultureInfo.InvariantCulture, $"FUND-{row.FundCode}-{row.PeriodStart:yyyyMMdd}-{row.PeriodEnd:yyyyMMdd}");

    /// <summary>The year when the caller may read it (the export of its worker list).</summary>
    internal Task<CompanyContribution?> ReadForExportAsync(Guid id, CancellationToken ct) => ReadableAsync(id, ct);

    private async Task<CompanyContribution?> ReadableAsync(Guid id, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(CompanyFundPermissions.Read, ct).ConfigureAwait(false))
        {
            return null;
        }

        var row = await db.Set<CompanyContribution>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        return row is not null && await scope.AllowsAsync(row, CompanyContributionAccess.Scope, "read", Source, ct).ConfigureAwait(false) ? row : null;
    }

    /// <summary>The row when the caller holds the permission through a grant covering its company and may read it; null otherwise.</summary>
    private async Task<CompanyContribution?> WritableAsync(Guid id, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return null;
        }

        var row = await db.Set<CompanyContribution>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        return row is not null && await scope.AllowsAsync(row, CompanyContributionAccess.Scope, "read", Source, ct).ConfigureAwait(false)
            && await caller.CoversCompanyAsync(permission, row.CompanyId, ct).ConfigureAwait(false) ? row : null;
    }

    private async Task<PeopleResult> DeniedAsync(Guid id, string permission, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<CompanyContribution>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct).ConfigureAwait(false);
        return row is null || !await scope.AllowsAsync(row, CompanyContributionAccess.Scope, "read", Source, ct).ConfigureAwait(false) ? PeopleResult.NotFound : PeopleResult.Forbidden();
    }

    private async Task<object> DetailAsync(CompanyContribution row, CancellationToken ct)
    {
        var shares = await db.Set<CompanyContributionShare>().AsNoTracking().Where(s => s.ContributionId == row.Id).OrderBy(s => s.RegionCode).ToListAsync(ct).ConfigureAwait(false);
        var steps = row.Calculation?.RootElement is { ValueKind: JsonValueKind.Object } calc && calc.TryGetProperty("steps", out var s) && s.ValueKind == JsonValueKind.Array
            ? s.EnumerateArray().Select(x => x.GetString()).ToList()
            : [];
        var view = View(row);
        return new
        {
            row = view,
            shares = shares.Select(x => new { region = x.RegionCode, share = x.Share.ToString("0.##########", CultureInfo.InvariantCulture), amount = Money(x.Amount) }).ToList(),
            steps,
            canApprove = row.Status == CompanyFundRules.Draft && !await OwnEmployment.SameAsync(db, row.EnteredBy, actor.UserId, ct).ConfigureAwait(false),
        };
    }

    private static object View(CompanyContribution r) => new
    {
        id = r.Id,
        companyId = r.CompanyId,
        fundCode = r.FundCode,
        periodStart = r.PeriodStart,
        periodEnd = r.PeriodEnd,
        baseKind = r.BaseKind,
        baseAmount = Money(r.BaseAmount),
        currencyCode = r.CurrencyCode,
        baseSource = r.BaseSource,
        fileIds = r.FileIds,
        status = r.Status,
        enteredBy = r.EnteredBy,
        approvedBy = r.ApprovedBy,
        approvedAt = r.ApprovedAt,
        policyVersionId = r.PolicyVersionId,
        rate = r.Rate?.ToString("0.##########", CultureInfo.InvariantCulture),
        liability = r.Liability is { } l ? Money(l) : null,
        distributed = r.Distributed is { } d ? Money(d) : null,
        undistributed = r.Undistributed is { } u ? Money(u) : null,
        eligibleWorkers = r.EligibleWorkers,
        lockedBy = r.LockedBy,
        lockedAt = r.LockedAt,
        accountingEventId = r.AccountingEventId,
        reversedBy = r.ReversedBy,
        reversedAt = r.ReversedAt,
        reverseReason = r.ReverseReason,
        rowVersion = r.RowVersion,
    };

    private static string Money(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);

    /// <summary>One transaction under the company's fund lock; refusals of the database become answers.</summary>
    private async Task<PeopleResult> InTransactionAsync(Guid companyId, Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.company_fund:" + companyId.ToString("D")}, 0))", ct).ConfigureAwait(false);
                result = await work().ConfigureAwait(false);
                if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(CompanyFundRules.Exists);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
        catch (PostgresException pg) when (pg.SqlState == "23514")
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }
}

/// <summary>
/// Proof files of a fund's base (owner type <c>hrm.company_contributions</c>, owner id the company): a reader of funds whose grant covers the company reads them (sensitive:
/// downloads are in the access log); a holder of the manage permission covering it adds them.
/// </summary>
internal sealed class CompanyFundFileOwner(HrmDbContext db, ICallerAccess caller) : IAttachmentOwner
{
    public string OwnerType => CompanyFundRules.OwnerType;

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        // The owner is a company: it exists when an employment, a pay group or a policy names it (no join across the module line).
        var known = await db.Set<Policy>().AsNoTracking().AnyAsync(p => p.CompanyId == ownerId, cancellationToken).ConfigureAwait(false)
            || await db.Set<PayGroup>().AsNoTracking().AnyAsync(g => g.CompanyId == ownerId, cancellationToken).ConfigureAwait(false);
        if (!known)
        {
            return null;
        }

        var read = await caller.CoversCompanyAsync(CompanyFundPermissions.Read, ownerId, cancellationToken).ConfigureAwait(false);
        var write = await caller.CoversCompanyAsync(CompanyFundPermissions.Manage, ownerId, cancellationToken).ConfigureAwait(false);
        return new AttachmentOwnerAccess(ownerId, read || write, write, read || write);
    }
}

/// <summary>
/// The worker list of a fund year (export type <c>hrm.company_fund_workers</c>: the eligible-worker list and, with a distribution, the distribution file) and the payable report
/// (<c>hrm.company_fund_payable</c>) as exportable lists (S1.54d G10, "an export"). The export engine asks as the requester, so permission, scope and the salary class apply
/// row by row exactly as on screen. Filters: <c>{id, eligibleOnly}</c> and <c>{companyId, endFrom, endTo}</c>; the cursor is the row offset.
/// </summary>
internal sealed class CompanyFundExportReader(IServiceProvider services, bool workers) : IExportRowReader
{
    private static readonly string[] WorkerColumns = ["employeeNo", "fundCode", "periodStart", "periodEnd", "region", "serviceDays", "eligible", "reason", "wages", "share", "currencyCode"];
    private static readonly string[] PayableColumns = ["fundCode", "periodStart", "periodEnd", "status", "region", "amount", "liability", "distributed", "undistributed", "currencyCode"];

    public string Code => workers ? CompanyFundRules.ExportWorkers : CompanyFundRules.ExportPayable;

    public string ReadPermission => workers ? CompanyFundPermissions.WorkersRead : CompanyFundPermissions.Read;

    /// <summary>The worker list states wages and shares (R-2626); what a fund with one eligible worker pays out is that worker's (R-2691).</summary>
    public bool HoldsPay => true;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => !workers;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn Column, string Access)>>(
            [.. (workers ? WorkerColumns : PayableColumns).Select(k => (new ExportColumn(k, k, workers && k is "wages" or "share" ? "salary" : null, false), "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var service = (CompanyFundService)Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<ICompanyFundService>(services);
        var filter = query.Filter.ValueKind == JsonValueKind.Object ? query.Filter : default;
        static string? Text(JsonElement f, string name) => f.ValueKind == JsonValueKind.Object && f.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var offset = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        if (workers)
        {
            if (!Guid.TryParse(Text(filter, "id"), out var id) || await service.ReadForExportAsync(id, cancellationToken).ConfigureAwait(false) is not { } row)
            {
                return new ExportPage(new List<JsonObject>(), null, []);
            }

            var eligibleOnly = filter.ValueKind == JsonValueKind.Object && filter.TryGetProperty("eligibleOnly", out var e) && e.ValueKind == JsonValueKind.True;
            var (items, total, amounts) = await service.WorkerRowsAsync(row, eligibleOnly, offset, limit, cancellationToken).ConfigureAwait(false);
            return new ExportPage(items, offset + items.Count < total ? (offset + items.Count).ToString(CultureInfo.InvariantCulture) : null, amounts ? ["wages", "share"] : []);
        }

        var all = await service.PayableRowsAsync(Guid.TryParse(Text(filter, "companyId"), out var c) ? c : null,
            DateOnly.TryParse(Text(filter, "endFrom"), CultureInfo.InvariantCulture, out var f) ? f : null,
            DateOnly.TryParse(Text(filter, "endTo"), CultureInfo.InvariantCulture, out var t) ? t : null, cancellationToken).ConfigureAwait(false);
        var page = all.Skip(offset).Take(limit).ToList();
        return new ExportPage(page, offset + page.Count < all.Count ? (offset + page.Count).ToString(CultureInfo.InvariantCulture) : null, []);
    }
}
