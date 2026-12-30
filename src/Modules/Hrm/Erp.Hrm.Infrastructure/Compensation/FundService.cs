using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Payroll;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>A sealed request for a fund entry or a profit allocation, kept for the second person (it holds amounts, so it is sealed with the customer's data key, never readable in the kernel's request table).</summary>
internal sealed record FundEntryPlan(string Mode, Guid CompanyId, Guid? AccountId, string Kind, decimal Amount, DateOnly Date, string? Scheme, decimal? Rate, string? Reason, int Earlier = 0);

/// <summary>
/// The provident fund (slice S1.44b Build item 5; FR-HRM-CMP-04, GHR-06, FR-XM-05, FR-XM-06, FR-XM-32, CR-100 S1.44b detail). HR opens and closes accounts (the contributions of a run arrive by themselves when it
/// locks, <see cref="ProvidentFundPosting"/>); a withdrawal, a payout, an adjustment or a profit allocation is asked for and takes effect only when a second person approves it (the account's holder never does).
/// The ledger only grows and an account's balance never goes below zero (database rules); a correction is a later entry. Balances and entries are salary-class data: a reader without the class sees accounts,
/// not money, and every read that shows money is access-logged. No rate, limit or share is in the code (AS-4): the allocation rate and date are what the customer enters.
/// </summary>
internal sealed class FundService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IHeldChanges held,
    IFieldEncryptorProvider keys,
    EmploymentApplier applier,
    FundStatementReader statements,
    ITemplateDocuments templates) : IFundService
{
    public const string SchemeInvalid = "errors.hrm.fund.scheme_invalid";
    public const string EmploymentUnknown = "errors.hrm.fund.employment_unknown";
    public const string AccountExists = "errors.hrm.fund.account_exists";
    public const string CloseBalance = "errors.hrm.fund.close_balance";
    public const string KindInvalid = "errors.hrm.fund.kind_invalid";
    public const string ReasonRequired = "errors.hrm.fund.reason_required";
    public const string DateFuture = "errors.hrm.fund.date_future";
    public const string Waiting = "errors.hrm.fund.request_waiting";
    public const string NoShares = "errors.hrm.fund.no_shares";
    public const string OwnAccount = "errors.hrm.fund.own_account";
    public const string TemplateMissing = "errors.hrm.fund.template_missing";
    public const string NoSalaryAccess = "errors.hrm.comp.salary_class_required";

    private static readonly string[] AmountFields = ["amount"];
    private static readonly string[] EntryKinds = [FundRules.KindWithdrawal, "payout", FundRules.KindAdjustment];

    /// <summary>Part G29 (R-3935): the profit of the scheme and day was shared before; the reason why it is shared again is missing.</summary>
    public const string SharedBefore = "errors.hrm.fund.shared_before";

    private DbContextScopeSource Source => new(db);

    // ----- accounts -----

    public async Task<PeopleResult> AccountsAsync(Guid companyId, Guid? employmentId, string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(FundPermissions.AccountsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = db.Set<ProvidentFundAccount>().AsNoTracking().Where(a => a.CompanyId == companyId);
        if (employmentId is { } e) { query = query.Where(a => a.EmploymentId == e); }
        if (!string.IsNullOrWhiteSpace(status)) { query = query.Where(a => a.Status == status); }
        query = await scope.ApplyAsync(query, ProvidentFundAccountAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderBy(a => a.EmploymentId).ThenBy(a => a.SchemeCode).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, accounts = await ShapeAsync(rows, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> OpenAsync(FundAccountRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(FundPermissions.AccountsCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.EmploymentId is null) { errors["employmentId"] = [PersonService.Required]; }
        var scheme = request.SchemeCode?.Trim();
        if (string.IsNullOrEmpty(scheme)) { errors["schemeCode"] = [PersonService.Required]; }
        else if (scheme.Length > 64 || scheme.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))) { errors["schemeCode"] = [SchemeInvalid]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == request.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return PeopleResult.NotFound;
        }

        var probe = new ProvidentFundAccount { CompanyId = employment.CompanyId, EmploymentId = employment.Id, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, ProvidentFundAccountAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound; // an employment outside the data scope is not described
        }

        if (employment.Status is not ("active" or "on_notice"))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [EmploymentUnknown] });
        }

        if (await db.Set<ProvidentFundAccount>().AsNoTracking().AnyAsync(a => a.EmploymentId == employment.Id && a.SchemeCode == scheme, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(AccountExists);
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(employment.CompanyId, now, cancellationToken).ConfigureAwait(false);
        // The currency the person is paid, and so contributes, in; the company's own without a pay group (S1.83f, R-2652: a contribution in another currency is refused).
        var currency = await FundTransfers.PayCurrencyAsync(db, employment.Id, today < employment.JoiningDate ? employment.JoiningDate : today, cancellationToken).ConfigureAwait(false)
            ?? (await db.Database.SqlQuery<string>($"select base_currency_code::text as \"Value\" from org.companies where id = {employment.CompanyId}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (currency is null)
        {
            return PeopleResult.NotFound;
        }

        var account = new ProvidentFundAccount
        {
            Id = Guid.CreateVersion7(now), CompanyId = employment.CompanyId, EmploymentId = employment.Id, SchemeCode = scheme!, OpenedOn = request.OpenedOn ?? today, CurrencyCode = currency,
            Status = "active", CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId,
        };
        db.Add(account);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        return new PeopleResult(PeopleOutcome.Created, Body: new { id = account.Id, status = account.Status });
    }

    public async Task<PeopleResult> CloseAsync(Guid accountId, FundCloseRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(FundPermissions.AccountsUpdate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        PeopleResult? result = null;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await FundLedger.LockAsync(db, accountId, cancellationToken).ConfigureAwait(false);
            var account = await db.Set<ProvidentFundAccount>().FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken).ConfigureAwait(false);
            if (account is null || !await scope.AllowsAsync(account, ProvidentFundAccountAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
            {
                result = PeopleResult.NotFound;
                return;
            }

            if (account.Status == "closed")
            {
                result = new PeopleResult(PeopleOutcome.Done, Body: new { id = account.Id, status = account.Status });
                return;
            }

            if (await FundLedger.BalanceAsync(db, account.Id, cancellationToken).ConfigureAwait(false) != 0m)
            {
                result = PeopleResult.Conflict(CloseBalance);
                return;
            }

            var now = clock.UtcNow;
            account.Status = "closed";
            account.ClosedOn = request.ClosedOn ?? await applier.TodayAsync(account.CompanyId, now, cancellationToken).ConfigureAwait(false);
            EmploymentApplier.Bump(account, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            result = new PeopleResult(PeopleOutcome.Done, Body: new { id = account.Id, status = account.Status });
        }).ConfigureAwait(false);
        return result!;
    }

    // ----- statements -----

    public async Task<PeopleResult> StatementAsync(Guid accountId, DateOnly? from, DateOnly? until, CancellationToken cancellationToken)
    {
        var (statement, problem) = await statements.ReadAsync(accountId, from, until, log: true, cancellationToken).ConfigureAwait(false);
        return problem is not null ? problem : new PeopleResult(PeopleOutcome.Done, Body: statement);
    }

    public async Task<PeopleResult> StatementFileAsync(Guid accountId, DateOnly? from, DateOnly? until, string? language, CancellationToken cancellationToken)
    {
        var (statement, problem) = await statements.ReadAsync(accountId, from, until, log: false, cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        if (!statement!.MoneyVisible)
        {
            return PeopleResult.Forbidden(NoSalaryAccess);
        }

        var lang = string.Equals(language, "ur", StringComparison.OrdinalIgnoreCase) ? "ur" : "en";
        var template = await templates.FindActiveAsync(FundStatementReader.TemplateCode, lang, FundStatementReader.EntityType, statement.CompanyId, cancellationToken).ConfigureAwait(false);
        if (template is null || template.ActiveVersionId is null)
        {
            return PeopleResult.Conflict(TemplateMissing);
        }

        statements.Use(from, until);
        TemplatePreview preview;
        try
        {
            preview = await templates.RenderAsync(template.Id, accountId, cancellationToken).ConfigureAwait(false);
        }
        catch (TemplateDocumentException ex)
        {
            return PeopleResult.Conflict(ex.ErrorKey);
        }

        if (preview.Pdf is null)
        {
            return PeopleResult.Conflict(TemplateMissing);
        }

        await accessLog.RecordAsync("hrm.provident_fund_ledger", statement.CompanyId, AmountFields, "export", statement.Entries.Count, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new RewardsFile(preview.Pdf, "pf-statement-" + statement.EmployeeNo + "-" + statement.To.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".pdf"));
    }

    // ----- entries and allocations (held for a second person) -----

    public async Task<PeopleResult> RequestEntryAsync(Guid accountId, FundEntryRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(FundPermissions.LedgerCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var kind = request.Kind?.Trim();
        if (kind is null) { errors["kind"] = [PersonService.Required]; }
        else if (!EntryKinds.Contains(kind)) { errors["kind"] = [KindInvalid]; }
        if (request.Amount is null) { errors["amount"] = [PersonService.Required]; }
        else if (request.Amount == 0m || decimal.Round(request.Amount.Value, 4) != request.Amount || (kind is FundRules.KindWithdrawal or "payout" && request.Amount < 0m)) { errors["amount"] = [FundRules.AmountInvalid]; }
        if (request.Date is null) { errors["date"] = [PersonService.Required]; }
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (kind == FundRules.KindAdjustment && reason is null) { errors["reason"] = [ReasonRequired]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await FundLedger.LockAsync(db, accountId, cancellationToken).ConfigureAwait(false);
                var account = await db.Set<ProvidentFundAccount>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken).ConfigureAwait(false);
                if (account is null || !await scope.AllowsActionAsync(account, ProvidentFundAccountAccess.Scope, FundPermissions.LedgerCreate, Source, cancellationToken).ConfigureAwait(false))
                {
                    result = PeopleResult.NotFound;
                    return;
                }

                if (!await scope.AllowsAsync(account, ProvidentFundAccountAccess.Scope, "update", Source, cancellationToken).ConfigureAwait(false))
                {
                    result = PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
                    return;
                }

                if (await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == account.EmploymentId && e.UserRef == actor.UserId, cancellationToken).ConfigureAwait(false))
                {
                    result = PeopleResult.Conflict(OwnAccount); // nobody moves money of their own fund account (FR-XM-32)
                    return;
                }

                var today = await applier.TodayAsync(account.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
                if (request.Date!.Value > today)
                {
                    result = PeopleResult.Fields(new Dictionary<string, string[]> { ["date"] = [DateFuture] });
                    return;
                }

                var balance = await FundLedger.BalanceOnAsync(db, account.Id, request.Date.Value, cancellationToken).ConfigureAwait(false);
                if (kind != FundRules.KindAdjustment)
                {
                    if (FundRules.CheckWithdrawal(request.Amount!.Value, balance, account.Status == "active" || kind == "payout") is { } refusal)
                    {
                        result = PeopleResult.Conflict(refusal);
                        return;
                    }
                }
                else if (balance + request.Amount!.Value < 0m)
                {
                    result = PeopleResult.Conflict(FundRules.ExceedsBalance);
                    return;
                }

                if ((await held.PendingAsync(FundEvents.EntryKind, account.Id, cancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    result = PeopleResult.Conflict(Waiting);
                    return;
                }

                var amount = kind is FundRules.KindWithdrawal or "payout" ? -request.Amount!.Value : request.Amount!.Value;
                var plan = new FundEntryPlan("entry", account.CompanyId, account.Id, kind!, amount, request.Date.Value, null, null, reason);
                var payload = PayHeldChanges.Seal(await keys.GetAsync(cancellationToken).ConfigureAwait(false), plan);
                var requestId = await held.SubmitAsync(new HeldChangeRequest(FundEvents.EntryKind, ProvidentFundAccountAccess.Scope.Resource, account.Id, payload, reason), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId });
            }).ConfigureAwait(false);
            return result!;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    public async Task<PeopleResult> AllocateAsync(FundAllocationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(FundPermissions.LedgerAllocate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.CompanyId is null) { errors["companyId"] = [PersonService.Required]; }
        var scheme = request.SchemeCode?.Trim();
        if (string.IsNullOrEmpty(scheme)) { errors["schemeCode"] = [PersonService.Required]; }
        if (request.RatePercent is null) { errors["ratePercent"] = [PersonService.Required]; }
        else if (request.RatePercent <= 0m || request.RatePercent > 100m) { errors["ratePercent"] = [FundRules.RateInvalid]; }
        if (request.Date is null) { errors["date"] = [PersonService.Required]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = request.CompanyId!.Value;
        var probe = new ProvidentFundAccount { CompanyId = company, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, ProvidentFundAccountAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var today = await applier.TodayAsync(company, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        if (request.Date!.Value > today)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["date"] = [DateFuture] });
        }

        var (shares, accountsUsed, closedSince) = await FundProfit.SharesAsync(db, company, scheme!, request.RatePercent!.Value, request.Date.Value,
            async q => await scope.ApplyAsync(q, ProvidentFundAccountAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (shares.Problem is not null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["ratePercent"] = [shares.Problem] });
        }

        // Who asks sees a balance and a share only of the people whose amounts they may read, and the total only when that is everybody in it (S1.92, R-2656).
        var shown = await FundAmounts.ShownAsync(fields, [.. accountsUsed, .. closedSince.Select(x => x.Account)], Source, cancellationToken).ConfigureAwait(false);
        var list = shares.Shares.Select(s => new { accountId = s.AccountId, employmentId = s.EmploymentId, balance = shown.Contains(s.AccountId) ? s.Balance : (decimal?)null, amount = shown.Contains(s.AccountId) ? s.Amount : (decimal?)null }).ToList();
        var total = shares.Shares.Sum(s => s.Amount);
        var totalShown = shares.Shares.All(s => shown.Contains(s.AccountId)) ? total : (decimal?)null;
        var leftOut = closedSince.Select(x => new
        {
            accountId = x.Account.Id, employmentId = x.Account.EmploymentId, employeeNo = x.EmployeeNo, name = x.Name, balance = shown.Contains(x.Account.Id) ? x.Balance : (decimal?)null, currencyCode = x.CurrencyCode,
        }).ToList(); // R-2650
        async Task LogAsync(int rows)
        {
            if (rows > 0)
            {
                await accessLog.RecordAsync(FundAmounts.Resource, company, AmountFields, "view", rows, cancellationToken).ConfigureAwait(false); // before the answer that shows them
            }
        }

        var left = leftOut.Count(x => x.balance is not null);
        // Part G29 (B130, R-3935): the scheme's profit of this very day was shared before. That may be right (an addition), so it is said and needs its reason, never forbidden.
        var earlier = await FundProfit.EarlierAsync(db, company, scheme!, request.Date.Value, cancellationToken).ConfigureAwait(false);
        var zone = await applier.ZoneAsync(company, cancellationToken).ConfigureAwait(false);
        var before = earlier.Select(x => new { on = x.On(zone), rate = x.Rate, accounts = x.Accounts }).ToList();
        if (request.Preview == true)
        {
            await LogAsync(list.Count(s => s.amount is not null) + left).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done,
                Body: new { companyId = company, schemeCode = scheme, ratePercent = request.RatePercent, date = request.Date, accounts = accountsUsed.Count, shares = list, total = totalShown, leftOut, earlier = before });
        }

        if (shares.Shares.Count == 0)
        {
            return PeopleResult.Conflict(NoShares);
        }

        if (earlier.Count > 0 && string.IsNullOrWhiteSpace(request.Reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [SharedBefore] });
        }

        try
        {
            PeopleResult? result = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await FundProfit.LockAsync(db, company, cancellationToken).ConfigureAwait(false);
                if ((await held.PendingAsync(FundEvents.EntryKind, company, cancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    result = PeopleResult.Conflict(Waiting);
                    return;
                }

                var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
                var plan = new FundEntryPlan("profit", company, null, FundRules.KindProfit, total, request.Date.Value, scheme, request.RatePercent, reason, earlier.Count);
                var payload = PayHeldChanges.Seal(await keys.GetAsync(cancellationToken).ConfigureAwait(false), plan);
                var requestId = await held.SubmitAsync(new HeldChangeRequest(FundEvents.EntryKind, "org.companies", company, payload, reason), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                result = new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId, accounts = shares.Shares.Count, total = totalShown, leftOut, earlier = before });
            }).ConfigureAwait(false);
            if (result!.Outcome == PeopleOutcome.Pending)
            {
                await LogAsync(left + (totalShown is null ? 0 : shares.Shares.Count)).ConfigureAwait(false);
            }

            return result;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(FundPermissions.AccountsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => e.Id);
        var query = await scope.ApplyAsync(db.Set<ProvidentFundAccount>().AsNoTracking().Where(a => own.Contains(a.EmploymentId)), ProvidentFundAccountAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderBy(a => a.SchemeCode).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { accounts = await ShapeAsync(rows, cancellationToken).ConfigureAwait(false) });
    }

    private async Task<List<Dictionary<string, object?>>> ShapeAsync(List<ProvidentFundAccount> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var balances = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => ids.Contains(t.AccountId)).GroupBy(t => t.AccountId)
            .Select(g => new { Id = g.Key, Sum = g.Sum(t => t.Amount) }).ToDictionaryAsync(x => x.Id, x => x.Sum, ct).ConfigureAwait(false);
        var empIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var people = await (from e in db.Set<Employment>().AsNoTracking()
                            join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                            where empIds.Contains(e.Id)
                            select new { e.Id, e.EmployeeNo, Person = p }).ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        var money = await FundAmounts.ShownAsync(fields, rows, Source, ct).ConfigureAwait(false);
        var moved = (await FundTransfers.Waiting(db).AsNoTracking().Where(a => ids.Contains(a.Id)).Select(a => a.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var list = new List<Dictionary<string, object?>>();
        foreach (var r in rows)
        {
            people.TryGetValue(r.EmploymentId, out var who);
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = r.Id, ["companyId"] = r.CompanyId, ["employmentId"] = r.EmploymentId, ["employeeNo"] = who?.EmployeeNo, ["name"] = who is null ? null : PersonService.DisplayName(who.Person),
                ["schemeCode"] = r.SchemeCode, ["openedOn"] = r.OpenedOn, ["closedOn"] = r.ClosedOn, ["currencyCode"] = r.CurrencyCode, ["status"] = r.Status, ["rowVersion"] = r.RowVersion,
            };
            if (money.Contains(r.Id)) { row["balance"] = balances.GetValueOrDefault(r.Id); }
            // S1.83f (R-2562): why the account of somebody who moved to another company is still open.
            if (r.Status == "active" && moved.Contains(r.Id)) { row["transfer"] = (await FundTransfers.PlanAsync(db, held, r, await applier.TodayAsync(r.CompanyId, clock.UtcNow, ct).ConfigureAwait(false), ct).ConfigureAwait(false))?.State; }
            list.Add(row);
        }

        if (money.Count > 0)
        {
            await accessLog.RecordAsync("hrm.provident_fund_ledger", rows[0].CompanyId, AmountFields, "view", money.Count, ct).ConfigureAwait(false);
        }

        return list;
    }
}
