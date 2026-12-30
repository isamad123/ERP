using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>A rate as asked for: the period, the pair, the value with its date and source, and the approved rate it replaces (null for the first).</summary>
internal sealed record PayPeriodRatePlan(Guid PayPeriodId, Guid CompanyId, string FromCurrency, string ToCurrency, decimal Rate, DateOnly RateDate, string SourceKind, Guid? ReferenceRateId, string? SourceText, Guid? Replaces);

/// <summary>A current row of the kernel's reference rates (<c>ref.exchange_rates</c>, read only: R-2055).</summary>
internal sealed record ReferenceRate(Guid Id, string Type, string FromCurrency, string ToCurrency, DateOnly RateDate, decimal Rate);

/// <summary>
/// The exchange rate of a pay period (slice S1.75b, FR-HRM-PAY-37; R-2055, R-2064): asked for with <c>hrm.pay_period_rates.manage</c> in the company's scope and always held for a
/// second person (kind <c>hrm.pay_period_rate.change</c>). The kernel's reference rates are only read, and only the one a person names is used.
/// </summary>
internal sealed class PayPeriodRateService(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IHeldChanges held) : IPayPeriodRateService
{
    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid payPeriodId, CancellationToken cancellationToken)
    {
        var (period, group, refusal) = await FindAsync(payPeriodId, PayPermissions.RatesRead, "read", cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var rows = await db.Set<PayPeriodRate>().AsNoTracking().Where(r => r.PayPeriodId == payPeriodId).OrderBy(r => r.FromCurrency).ThenByDescending(r => r.CreatedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var needed = await PayPeriodRateApplier.NeededAsync(db, period!, cancellationToken).ConfigureAwait(false);
        var codes = needed.Union(rows.Select(r => r.FromCurrency)).Order(StringComparer.Ordinal).ToList();
        var currencies = new List<object>();
        foreach (var code in codes)
        {
            var live = rows.FirstOrDefault(r => r.FromCurrency == code && r.SupersededAt is null);
            var waiting = await held.PendingAsync(PayPeriodRateRules.ChangeKind, SubjectOf(payPeriodId, code), cancellationToken).ConfigureAwait(false);
            var pending = waiting.Count > 0 ? waiting[0] : null;
            currencies.Add(new
            {
                currencyCode = code,
                needed = needed.Contains(code),
                current = live is null ? null : View(live),
                pending = pending is null ? null : new { requestId = pending.RequestId, requestedAt = pending.RequestedAt, mine = pending.Mine },
                history = rows.Where(r => r.FromCurrency == code && r.SupersededAt is not null).Select(View).ToList(),
            });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            payPeriodId, companyId = period!.CompanyId, payGroupId = group!.Id, periodStart = period.StartDate, periodEnd = period.EndDate, currencyCode = group.CurrencyCode,
            closed = period.Status == "closed", @fixed = await PayPeriodRateApplier.FixedAsync(db, payPeriodId, cancellationToken).ConfigureAwait(false), currencies,
        });
    }

    public async Task<PeopleResult> ReferencesAsync(Guid payPeriodId, string? currency, CancellationToken cancellationToken)
    {
        var (period, group, refusal) = await FindAsync(payPeriodId, PayPermissions.RatesManage, "manage", cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var from = currency?.Trim().ToUpperInvariant() ?? string.Empty;
        var into = group!.CurrencyCode;
        var end = period!.EndDate.AddDays(31);
        var rows = await db.Database.SqlQuery<ReferenceRate>($"""
            select r.id as "Id", t.code as "Type", r.from_currency::text as "FromCurrency", r.to_currency::text as "ToCurrency", r.rate_date as "RateDate", r.rate as "Rate"
              from ref.exchange_rates r join ref.exchange_rate_types t on t.id = r.rate_type_id
             where r.superseded_at is null and r.from_currency = {from} and r.to_currency = {into} and r.rate_date <= {end}
             order by r.rate_date desc, t.code limit 60
            """).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows.Select(r => new { id = r.Id, type = r.Type, rateDate = r.RateDate, rate = Text(r.Rate) }).ToList() });
    }

    public async Task<PeopleResult> RequestAsync(Guid payPeriodId, PayPeriodRateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ct = cancellationToken;
        var (period, group, refusal) = await FindAsync(payPeriodId, PayPermissions.RatesManage, "manage", ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var from = request.FromCurrency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(from))
        {
            errors["fromCurrency"] = [PersonService.Required];
        }
        else if (from == group!.CurrencyCode)
        {
            errors["fromCurrency"] = [PayPeriodRateRules.CurrencyNotNeeded];
        }
        else if (from.Length != 3 || !(await db.Database.SqlQuery<bool>($"select exists (select 1 from ref.currencies where code = {from}) as \"Value\"").ToListAsync(ct).ConfigureAwait(false))[0])
        {
            errors["fromCurrency"] = [PayPeriodRateRules.CurrencyUnknown];
        }

        var typed = request.Rate is not null || request.RateDate is not null || !string.IsNullOrWhiteSpace(request.Source);
        ReferenceRate? reference = null;
        if (request.ReferenceRateId is { } referenceId)
        {
            if (typed)
            {
                errors["referenceRateId"] = [PayPeriodRateRules.ReferenceOrManual];
            }
            else if (errors.Count == 0)
            {
                reference = await PayPeriodRateApplier.ReferenceAsync(db, referenceId, from!, group!.CurrencyCode, ct).ConfigureAwait(false);
                if (reference is null)
                {
                    errors["referenceRateId"] = [PayPeriodRateRules.ReferenceInvalid];
                }
            }
        }
        else
        {
            if (request.Rate is not { } rate || !PayPeriodRateRules.RateFits(rate))
            {
                errors["rate"] = [request.Rate is null ? PersonService.Required : PayPeriodRateRules.RateInvalid];
            }

            if (request.RateDate is null)
            {
                errors["rateDate"] = [PersonService.Required];
            }

            if (string.IsNullOrWhiteSpace(request.Source) || request.Source.Trim().Length > PayPeriodRateRules.SourceLength)
            {
                errors["source"] = [string.IsNullOrWhiteSpace(request.Source) ? PersonService.Required : PersonService.TooLong];
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var subject = SubjectOf(payPeriodId, from!);
        PeopleResult result = PeopleResult.NotFound;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_periods where id = {payPeriodId} for update", ct).ConfigureAwait(false); // one request at a time for a period
            if ((await held.PendingAsync(PayPeriodRateRules.ChangeKind, subject, ct).ConfigureAwait(false)).Count > 0)
            {
                result = PeopleResult.Conflict(PayPeriodRateRules.Pending);
                return;
            }

            var live = await PayPeriodRateApplier.LiveAsync(db, payPeriodId, from!, ct).ConfigureAwait(false);
            var plan = new PayPeriodRatePlan(payPeriodId, period!.CompanyId, from!, group!.CurrencyCode, reference?.Rate ?? request.Rate!.Value, reference?.RateDate ?? request.RateDate!.Value,
                reference is null ? PayPeriodRateRules.Manual : PayPeriodRateRules.Reference, reference?.Id, reference is null ? request.Source!.Trim() : reference.Type, live?.Id);
            if (await PayPeriodRateApplier.CheckAsync(db, plan, ct).ConfigureAwait(false) is { } problem)
            {
                result = PeopleResult.Conflict(problem);
                return;
            }

            if (live is not null && live.Rate != plan.Rate && (await db.UnseenAsync("hrm.pay_period_rates", ct).ConfigureAwait(false)).Contains("rate"))
            {
                result = PeopleResult.Forbidden(FieldShaping.NotEditable); // the rate in place was not shown to them (R-3198)
                return;
            }

            var requestId = await held.SubmitAsync(new HeldChangeRequest(PayPeriodRateRules.ChangeKind, "hrm.pay_period_rates", subject, JsonSerializer.Serialize(plan, JsonSerializerOptions.Web),
                string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim()), tx.GetDbTransaction(), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            result = new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId, currencyCode = plan.FromCurrency, rate = Text(plan.Rate), rateDate = plan.RateDate });
        }).ConfigureAwait(false);
        return result;
    }

    private async Task<(PayPeriod? Period, PayGroup? Group, PeopleResult? Refusal)> FindAsync(Guid payPeriodId, string permission, string action, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false))
        {
            return (null, null, PeopleResult.Forbidden());
        }

        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == payPeriodId, ct).ConfigureAwait(false);
        if (period is null || !await scope.AllowsAsync(PayPeriodRateApplier.Probe(period.CompanyId), PayPeriodRateAccess.Scope, action, Source, ct).ConfigureAwait(false))
        {
            return (null, null, PeopleResult.NotFound);
        }

        return (period, await db.Set<PayGroup>().AsNoTracking().FirstAsync(g => g.Id == period.PayGroupId, ct).ConfigureAwait(false), null);
    }

    /// <summary>The id a held request is kept under: one per period and currency.</summary>
    private static Guid SubjectOf(Guid period, string currency) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"hrm.pay_period_rate|{period:D}|{currency}")).AsSpan(0, 16));

    private static object View(PayPeriodRate r) => new
    {
        id = r.Id, rate = Text(r.Rate), rateDate = r.RateDate, sourceKind = r.SourceKind, source = r.SourceText, requestedBy = r.CreatedBy, approvedBy = r.ApprovedBy, approvedAt = r.CreatedAt, supersededAt = r.SupersededAt,
    };

    internal static string Text(decimal rate) => rate.ToString("0.0###########", CultureInfo.InvariantCulture);
}

/// <summary>Reads, checks and writes of a pay period's rate on a context's open transaction (shared by the request and its approval).</summary>
internal static class PayPeriodRateApplier
{
    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];

    public static PayPeriodRate Probe(Guid company) => new() { CompanyId = company, FromCurrency = string.Empty, ToCurrency = string.Empty, SourceKind = PayPeriodRateRules.Manual };

    public static Task<PayPeriodRate?> LiveAsync(HrmDbContext db, Guid period, string from, CancellationToken ct) =>
        db.Set<PayPeriodRate>().AsNoTracking().FirstOrDefaultAsync(r => r.PayPeriodId == period && r.FromCurrency == from && r.SupersededAt == null, ct);

    /// <summary>Whether a run that pays the period in full is locked or later: a rate of the period is then not corrected any more (the database refuses it too).</summary>
    public static Task<bool> FixedAsync(HrmDbContext db, Guid period, CancellationToken ct) =>
        db.Set<PayRun>().AsNoTracking().AnyAsync(r => r.PayPeriodId == period && (r.Kind == PayRunKinds.Regular || r.Kind == PayRunKinds.FinalSettlement || r.Kind == PayRunKinds.Correction) && Final.Contains(r.Status), ct);

    public static async Task<ReferenceRate?> ReferenceAsync(HrmDbContext db, Guid id, string from, string into, CancellationToken ct) =>
        (await db.Database.SqlQuery<ReferenceRate>($"""
            select r.id as "Id", t.code as "Type", r.from_currency::text as "FromCurrency", r.to_currency::text as "ToCurrency", r.rate_date as "RateDate", r.rate as "Rate"
              from ref.exchange_rates r join ref.exchange_rate_types t on t.id = r.rate_type_id
             where r.id = {id} and r.superseded_at is null and r.from_currency = {from} and r.to_currency = {into}
            """).ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault();

    /// <summary>The currencies, other than the group's, that the compensation of its employees is agreed in on some day of the period.</summary>
    public static async Task<List<string>> NeededAsync(HrmDbContext db, PayPeriod period, CancellationToken ct) =>
        (await NeededAsync(db, [period.Id], ct).ConfigureAwait(false)).GetValueOrDefault(period.Id) ?? [];

    /// <summary>The same for many periods in one read (the overview of all companies); a period that needs none is left out.</summary>
    public static async Task<Dictionary<Guid, List<string>>> NeededAsync(HrmDbContext db, IReadOnlyCollection<Guid> periodIds, CancellationToken ct) =>
        (await (from p in db.Set<PayPeriod>().AsNoTracking()
                join g in db.Set<PayGroup>().AsNoTracking() on p.PayGroupId equals g.Id
                join a in db.Set<EmploymentAssignment>().AsNoTracking() on (Guid?)g.Id equals a.PayGroupId
                join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                join c in CompensationPlanner.Live(db.Set<CompensationAssignment>().AsNoTracking()) on e.Id equals c.EmploymentId
                where periodIds.Contains(p.Id) && a.ValidFrom <= p.EndDate && (a.ValidTo == null || a.ValidTo > p.StartDate) && e.Status != "cancelled"
                      && (e.SeparationDate == null || e.SeparationDate >= p.StartDate)
                      && c.ValidFrom <= p.EndDate && (c.ValidTo == null || c.ValidTo > p.StartDate) && c.CurrencyCode != g.CurrencyCode
                select new { p.Id, c.CurrencyCode }).Distinct().ToListAsync(ct).ConfigureAwait(false))
        .GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.Select(x => x.CurrencyCode).Order(StringComparer.Ordinal).ToList());

    /// <summary>Whether a salary of the user's own is paid at the plan's rate: agreed in its currency, on some day of the period, in the period's pay group (R-2184).</summary>
    public static Task<bool> PaidAtAsync(HrmDbContext db, PayPeriodRatePlan plan, Guid user, CancellationToken ct) =>
        (from p in db.Set<PayPeriod>().AsNoTracking()
         join a in db.Set<EmploymentAssignment>().AsNoTracking() on (Guid?)p.PayGroupId equals a.PayGroupId
         join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
         join c in CompensationPlanner.Live(db.Set<CompensationAssignment>().AsNoTracking()) on e.Id equals c.EmploymentId
         where p.Id == plan.PayPeriodId && db.Set<Employment>().Any(o => o.PersonId == e.PersonId && o.UserRef == user) && e.Status != "cancelled" && a.ValidFrom <= p.EndDate && (a.ValidTo == null || a.ValidTo > p.StartDate)
               && c.ValidFrom <= p.EndDate && (c.ValidTo == null || c.ValidTo > p.StartDate) && c.CurrencyCode == plan.FromCurrency
         select e.Id).AnyAsync(ct);

    /// <summary>The refusal the plan would meet now, or null.</summary>
    public static async Task<string?> CheckAsync(HrmDbContext db, PayPeriodRatePlan plan, CancellationToken ct)
    {
        var period = await db.Set<PayPeriod>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == plan.PayPeriodId && p.CompanyId == plan.CompanyId, ct).ConfigureAwait(false);
        if (period is null)
        {
            return "errors.data.not_found";
        }

        if (period.Status == "closed")
        {
            return PayPeriodRateRules.PeriodClosed;
        }

        var live = await LiveAsync(db, plan.PayPeriodId, plan.FromCurrency, ct).ConfigureAwait(false);
        if (live?.Id != plan.Replaces || !await db.Set<PayGroup>().AsNoTracking().AnyAsync(g => g.Id == period.PayGroupId && g.CurrencyCode == plan.ToCurrency, ct).ConfigureAwait(false))
        {
            return PayPeriodRateRules.Changed;
        }

        if (live is not null && await FixedAsync(db, plan.PayPeriodId, ct).ConfigureAwait(false))
        {
            return PayPeriodRateRules.Fixed;
        }

        // The reference rate is still the kernel's current one, with the value that was asked for.
        return plan.ReferenceRateId is { } id && (await ReferenceAsync(db, id, plan.FromCurrency, plan.ToCurrency, ct).ConfigureAwait(false))?.Rate != plan.Rate ? PayPeriodRateRules.ReferenceInvalid : null;
    }

    public static async Task ApplyAsync(HrmDbContext db, PayPeriodRatePlan plan, Guid requester, Guid approver, DateTimeOffset now, CancellationToken ct)
    {
        if (plan.Replaces is { } old)
        {
            var row = await db.Set<PayPeriodRate>().FirstAsync(r => r.Id == old, ct).ConfigureAwait(false);
            row.SupersededAt = now;
            EmploymentApplier.Bump(row, now, approver);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        db.Add(new PayPeriodRate
        {
            Id = Guid.CreateVersion7(now), CompanyId = plan.CompanyId, PayPeriodId = plan.PayPeriodId, FromCurrency = plan.FromCurrency, ToCurrency = plan.ToCurrency, Rate = plan.Rate, RateDate = plan.RateDate,
            SourceKind = plan.SourceKind, ReferenceRateId = plan.ReferenceRateId, SourceText = plan.SourceText, ApprovedBy = approver, CreatedAt = now, CreatedBy = requester, UpdatedAt = now, UpdatedBy = approver, RowVersion = 1,
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Puts a rate in force when a second person approves it (R-2064, FR-XM-32: the kernel refuses the requester, the database too). The approver needs
/// <c>hrm.pay_period_rates.approve</c> in the company's scope and is not a person whose own salary is paid at the rate (R-2184). The runs of the period are held while it is applied, so a run being locked and a correction follow each other.
/// </summary>
internal sealed class PayPeriodRateHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor) : IHeldChangeHandler
{
    public string Kind => PayPeriodRateRules.ChangeKind;

    public string ApprovePermission => PayPermissions.RatesApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return false;
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        return await scope.AllowsAsync(PayPeriodRateApplier.Probe(plan.CompanyId), PayPeriodRateAccess.Scope, "approve", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, ct).ConfigureAwait(false);
        if (apply)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_runs where pay_period_id = {plan.PayPeriodId} order by id for share", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.pay_periods where id = {plan.PayPeriodId} for update", ct).ConfigureAwait(false);
        }

        if (await PayPeriodRateApplier.CheckAsync(db, plan, ct).ConfigureAwait(false) is { } problem)
        {
            return new HeldChangeProblem(problem);
        }

        if (await PayPeriodRateApplier.PaidAtAsync(db, plan, actor.UserId, ct).ConfigureAwait(false))
        {
            return new HeldChangeProblem(PayPeriodRateRules.OwnPay);
        }

        if (!apply)
        {
            return null;
        }

        try
        {
            await PayPeriodRateApplier.ApplyAsync(db, plan, change.RequestedBy, actor.UserId, clock.UtcNow, ct).ConfigureAwait(false);
            return null;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: "ck_pay_period_rates_rules" or "uq_pay_period_rates_pay_period_id_from_currency" })
        {
            return new HeldChangeProblem(PayPeriodRateRules.Changed);
        }
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await PayHeldChanges.OnAsync(services, transaction, cancellationToken).ConfigureAwait(false);
        var at = await (from p in db.Set<PayPeriod>().AsNoTracking()
                        join g in db.Set<PayGroup>().AsNoTracking() on p.PayGroupId equals g.Id
                        where p.Id == plan.PayPeriodId
                        select new { g.Code, g.NameI18n, p.StartDate, p.EndDate }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var subject = at?.NameI18n.RootElement.EnumerateObject().ToDictionary(n => n.Name, n => string.Create(CultureInfo.InvariantCulture, $"{at.Code} {n.Value.GetString()} {at.StartDate:yyyy-MM-dd}..{at.EndDate:yyyy-MM-dd}"), StringComparer.Ordinal);
        var before = plan.Replaces is { } id ? await db.Set<PayPeriodRate>().AsNoTracking().Where(r => r.Id == id).Select(r => (decimal?)r.Rate).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) : null;
        List<HeldChangeDetail> details = [new("hrm.pay.change.detail.rate", "text", Text: $"1 {plan.FromCurrency} = {PayPeriodRateService.Text(plan.Rate)} {plan.ToCurrency}")];
        if (before is { } now)
        {
            details.Add(new HeldChangeDetail("hrm.pay.change.detail.rate_before", "text", Text: $"1 {plan.FromCurrency} = {PayPeriodRateService.Text(now)} {plan.ToCurrency}"));
        }

        details.Add(new HeldChangeDetail("hrm.pay.change.detail.rate_date", "date", Date: plan.RateDate));
        details.Add(new HeldChangeDetail("hrm.pay.change.detail.rate_source", "text", Text: plan.SourceText));
        return new HeldChangeDescription(subject, details);
    }

    private static PayPeriodRatePlan? Read(HeldChange change)
    {
        try
        {
            return JsonSerializer.Deserialize<PayPeriodRatePlan>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
