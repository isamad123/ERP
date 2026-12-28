using System.Globalization;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>The figures of a total rewards statement (slice S1.44b Build item 7), all in the currency of the pay; <see cref="Parts"/> are the sections as plain dictionaries (the endpoint's JSON and the template's data).</summary>
internal sealed record RewardsView(Guid EmploymentId, Guid CompanyId, string EmployeeNo, string Name, int Year, string CurrencyCode, DateOnly? From, DateOnly? To, IReadOnlyDictionary<string, object?> Parts);

/// <summary>
/// Reads an employee's total rewards for a tax year (slice S1.44b Build item 7; FR-HRM-CMP-06, GHR-06, CR-100 S1.44b detail, Q6): the pay of the year from the locked runs (a reversed result is left out), the employer's
/// share of the benefit premiums while the person was enrolled, the provident fund (contributions, profit and closing balance) and the liability balances at the year's end. Everything is read from records that already
/// exist; nothing is worked out with a rule of its own. The employee's own employment is reachable by the data scope of their role, anybody else's by the scope of theirs; only a reader with the salary class sees money.
/// </summary>
internal sealed class RewardsStatementReader(
    HrmDbContext db,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog)
{
    public const string EntityType = "hrm.total_rewards";

    /// <summary>The code of the statement's template (one per language).</summary>
    public const string TemplateCode = "total_rewards";

    public const string YearInvalid = "errors.hrm.rewards.year_invalid";
    public const string NoSalaryAccess = "errors.hrm.comp.salary_class_required";

    private static readonly string[] Final = ["locked", "paid", "posted", "closed"];
    private static readonly string[] Logged = ["gross", "net"];
    private (Guid Employment, int Year)? _use;

    /// <summary>The statement the next template rendering of this scope is for (the template service passes only an owner id; a statement is not a stored record).</summary>
    public void Use(Guid employmentId, int year) => _use = (employmentId, year);

    internal (Guid Employment, int Year)? InUse => _use;

    public async Task<(RewardsView? View, PeopleResult? Problem)> ReadAsync(Guid employmentId, int year, bool log, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(FundPermissions.RewardsRead, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        if (year < 1900 || year > 2200)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["year"] = [YearInvalid] }));
        }

        var source = new DbContextScopeSource(db);
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, FundPermissions.RewardsRead, source, ct).ConfigureAwait(false)) // the right for this person (S1.84b, R-2297)
        {
            return (null, PeopleResult.NotFound);
        }

        var plan = await fields.PlanAsync(PayResultAccess.Fields, PayResultAccess.Scope, "read", source, ct).ConfigureAwait(false);
        var access = (await plan.ResolveAsync([new PayResult { CompanyId = employment.CompanyId, EmploymentId = employment.Id }], source, ct).ConfigureAwait(false))[0];
        if (!access.Shows("gross") || !access.Shows("net"))
        {
            return (null, PeopleResult.Forbidden(NoSalaryAccess));
        }

        var person = await db.Set<Person>().AsNoTracking().FirstAsync(p => p.Id == employment.PersonId, ct).ConfigureAwait(false);
        // Review M6: a section shows only what the reader could read on its own table: its read permission, the data scope of the rows and the salary class of its amounts.
        async Task<bool> MayAsync<T>(string permission, FieldCatalog catalog, ScopeTarget<T> target, T probe, string field)
            where T : class, Erp.BuildingBlocks.Domain.Entities.IEntity
        {
            if (!await permissions.HasPermissionAsync(permission, ct).ConfigureAwait(false) || !await scope.AllowsAsync(probe, target, "read", source, ct).ConfigureAwait(false))
            {
                return false;
            }

            var one = (await (await fields.PlanAsync(catalog, target, "read", source, ct).ConfigureAwait(false)).ResolveAsync([probe], source, ct).ConfigureAwait(false))[0];
            return one.Shows(field);
        }

        // The ledger names no person, so its entries are judged at the account they belong to (as FundStatementReader does): judged by its own scope, nobody ever saw their own fund here (G1, R-3463).
        var account = new ProvidentFundAccount { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
        var fundVisible = await permissions.HasPermissionAsync(FundPermissions.AccountsRead, ct).ConfigureAwait(false)
            && await scope.AllowsActionAsync(account, ProvidentFundAccountAccess.Scope, FundPermissions.LedgerRead, source, ct).ConfigureAwait(false)
            && (await (await fields.PlanAsync(ProvidentFundLedgerAccess.Fields, ProvidentFundLedgerAccess.Scope, "read", source, ct).ConfigureAwait(false))
                .ResolveAsync([new ProvidentFundLedger { CompanyId = employment.CompanyId }], source, ct).ConfigureAwait(false))[0].Shows("amount");
        var liabilitiesVisible = await MayAsync(FundPermissions.AccrualsRead, LiabilityAccrualAccess.Fields, LiabilityAccrualAccess.Scope, new LiabilityAccrual { CompanyId = employment.CompanyId, EmploymentId = employment.Id, CurrencyCode = string.Empty }, "balance").ConfigureAwait(false);
        var benefitsVisible = await MayAsync(CompensationPermissions.EnrollmentsRead, BenefitEnrollmentAccess.Fields, BenefitEnrollmentAccess.Scope, new BenefitEnrollment { CompanyId = employment.CompanyId, EmploymentId = employment.Id }, "employer_premium").ConfigureAwait(false);
        var hiddenSections = new List<string>();
        if (!fundVisible) { hiddenSections.Add("provident_fund"); }
        if (!liabilitiesVisible) { hiddenSections.Add("liabilities"); }
        if (!benefitsVisible) { hiddenSections.Add("benefits"); }

        var reversed = db.Set<PayResultReversal>().Select(r => r.ResultId);
        var results = await (from r in db.Set<PayResult>().AsNoTracking()
                             join run in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run.Id
                             join p in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals p.Id
                             where r.EmploymentId == employmentId && r.TaxYear == year && Final.Contains(run.Status) && !reversed.Contains(r.Id) && !Erp.Hrm.Contracts.Payroll.PayRunKinds.NotIncome.Contains(run.Kind)
                             select new { r.Id, r.Gross, r.Deductions, r.Net, r.EmployerCost, r.PayPeriodId, run.CurrencyCode, run.Kind, p.StartDate, p.EndDate }).ToListAsync(ct).ConfigureAwait(false);
        // S1.82a (R-2105): "already paid" is pay received early, not a deduction of the year.
        var early = await Payroll.EarlySalary.EarlySalaryLedger.TakenByResultAsync(db, [.. results.Select(r => r.Id)], ct).ConfigureAwait(false);
        results = [.. results.Select(r => early.TryGetValue(r.Id, out var taken) ? new { r.Id, r.Gross, Deductions = r.Deductions - taken, Net = r.Net + taken, r.EmployerCost, r.PayPeriodId, r.CurrencyCode, r.Kind, r.StartDate, r.EndDate } : r)];
        var currency = results.Select(r => r.CurrencyCode).FirstOrDefault() ?? string.Empty;
        DateOnly? from = results.Count == 0 ? null : results.Min(r => r.StartDate);
        DateOnly? to = results.Count == 0 ? null : results.Max(r => r.EndDate);
        var resultIds = results.Select(r => r.Id).ToList();
        var byKind = await (from l in db.Set<PayResultLine>().AsNoTracking()
                            join c in db.Set<PayComponent>().AsNoTracking() on l.ComponentId equals c.Id
                            where resultIds.Contains(l.ResultId)
                            group l by new { l.ComponentId, c.Code, c.Kind, c.NameI18n } into g
                            select new { g.Key.ComponentId, g.Key.Code, g.Key.Kind, g.Key.NameI18n, Amount = g.Sum(x => x.Amount) }).ToListAsync(ct).ConfigureAwait(false);
        var earlyLines = await Payroll.EarlySalary.EarlySalaryLedger.TakenByComponentAsync(db, resultIds, ct).ConfigureAwait(false);
        byKind = [.. byKind.Select(l => earlyLines.TryGetValue(l.ComponentId, out var taken) ? new { l.ComponentId, l.Code, l.Kind, l.NameI18n, Amount = l.Amount - taken } : l)
            .Where(l => l.Amount != 0m || !earlyLines.ContainsKey(l.ComponentId))];

        List<object?> Section(params string[] kinds) => [.. byKind.Where(l => kinds.Contains(l.Kind)).OrderBy(l => l.Code, StringComparer.Ordinal).Select(l => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = l.Code, ["name"] = Name(l.NameI18n, "en", l.Code), ["name_ur"] = Name(l.NameI18n, "ur", l.Code), ["amount"] = l.Amount,
        })];

        // Benefits: the employer's and the employee's premium for each pay period the person was enrolled on the period's last day.
        var enrolments = !benefitsVisible ? [] : await (from e in db.Set<BenefitEnrollment>().AsNoTracking()
                                join p in db.Set<BenefitPlan>().AsNoTracking() on e.PlanId equals p.Id
                                where e.EmploymentId == employmentId
                                select new { e.Id, e.ValidFrom, e.ValidTo, e.EmployeePremium, e.EmployerPremium, e.CoveredRelationIds, p.Code, p.Kind, p.Provider, p.NameI18n }).ToListAsync(ct).ConfigureAwait(false);
        var regular = results.Where(r => r.Kind == "regular").Select(r => r.EndDate).Distinct().ToList();
        var benefits = new List<object?>();
        foreach (var e in enrolments)
        {
            var periods = regular.Count(d => e.ValidFrom <= d && (e.ValidTo == null || e.ValidTo > d));
            if (periods == 0)
            {
                continue;
            }

            benefits.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = e.Code, ["name"] = Name(e.NameI18n, "en", e.Code), ["name_ur"] = Name(e.NameI18n, "ur", e.Code), ["kind"] = e.Kind, ["provider"] = e.Provider, ["periods"] = periods,
                ["covered"] = e.CoveredRelationIds.Length, ["employee_premium"] = (e.EmployeePremium ?? 0m) * periods, ["employer_premium"] = (e.EmployerPremium ?? 0m) * periods,
            });
        }

        // Provident fund: contributions and profit dated inside the year's periods, and the balance at its end.
        var funds = new List<object?>();
        if (fundVisible && to is { } end && from is { } start)
        {
            var accounts = await db.Set<ProvidentFundAccount>().AsNoTracking().Where(a => a.EmploymentId == employmentId).OrderBy(a => a.SchemeCode).ToListAsync(ct).ConfigureAwait(false);
            foreach (var a in accounts)
            {
                var entries = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => t.AccountId == a.Id && t.EntryDate <= end).ToListAsync(ct).ConfigureAwait(false);
                var statement = FundRules.Statement([.. entries.Select(t => new FundEntryView(t.Id, t.EntryDate, t.Kind, t.Amount, t.Reference))], start, end);
                decimal Of(string kind) => statement.Totals.Where(t => t.Kind == kind).Sum(t => t.Amount);
                funds.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["scheme"] = a.SchemeCode, ["currency"] = a.CurrencyCode, ["opening"] = statement.Opening, ["employee"] = Of(FundRules.KindEmployee), ["employer"] = Of(FundRules.KindEmployer),
                    ["profit"] = Of(FundRules.KindProfit), ["other"] = statement.Totals.Where(t => t.Kind is not (FundRules.KindEmployee or FundRules.KindEmployer or FundRules.KindProfit)).Sum(t => t.Amount), ["closing"] = statement.Closing,
                });
            }
        }

        // Liabilities: the chain's balance after the last row of a period that ended by the year's end (what the company owes; shown, never paid out here).
        var liabilities = new List<object?>();
        if (liabilitiesVisible && to is { } yearEnd)
        {
            var rows = await (from a in db.Set<LiabilityAccrual>().AsNoTracking()
                              join p in db.Set<PayPeriod>().AsNoTracking() on a.PayPeriodId equals p.Id
                              where a.EmploymentId == employmentId && p.EndDate <= yearEnd
                              select new { a.Kind, a.Balance, a.Movement, a.CurrencyCode, a.CreatedAt, a.Seq }).ToListAsync(ct).ConfigureAwait(false);
            foreach (var g in rows.GroupBy(r => r.Kind).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                liabilities.Add(new Dictionary<string, object?>(StringComparer.Ordinal) { ["kind"] = g.Key, ["balance"] = g.Sum(r => r.Movement), ["currency"] = g.First().CurrencyCode });
            }
        }

        var parts = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["pay"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["gross"] = results.Sum(r => r.Gross), ["deductions"] = results.Sum(r => r.Deductions), ["net"] = results.Sum(r => r.Net), ["employer_cost"] = results.Sum(r => r.EmployerCost), ["periods"] = regular.Count,
                ["earnings"] = Section("earning"), ["deduction_lines"] = Section("deduction"), ["employer_lines"] = Section("employer_contribution"), ["others"] = Section("reimbursement", "informational"),
            },
            ["benefits"] = benefits,
            ["provident_fund"] = funds,
            ["liabilities"] = liabilities,
            ["hidden"] = hiddenSections,
        };
        if (log)
        {
            await accessLog.RecordAsync("hrm.pay_results", employment.CompanyId, Logged, "view", results.Count + 1, ct).ConfigureAwait(false);
        }

        return (new RewardsView(employment.Id, employment.CompanyId, employment.EmployeeNo, PersonService.DisplayName(person), year, currency, from, to, parts), null);
    }

    private static string Name(System.Text.Json.JsonDocument names, string language, string fallback)
    {
        var root = names.RootElement;
        if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var key in new[] { language, "en" })
            {
                if (root.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                {
                    return v.GetString()!;
                }
            }
        }

        return fallback;
    }
}

/// <summary>The total rewards statement (slice S1.44b Build item 7; FR-HRM-CMP-06, GHR-06): the figures, a document of the <c>total_rewards</c> template, and the caller's own employments.</summary>
internal sealed class RewardsService(
    HrmDbContext db,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    RewardsStatementReader reader,
    ITemplateDocuments templates,
    ISensitiveAccessLog accessLog) : IRewardsService
{
    public const string TemplateMissing = "errors.hrm.rewards.template_missing";

    public async Task<PeopleResult> StatementAsync(Guid employmentId, int year, CancellationToken cancellationToken)
    {
        var (view, problem) = await reader.ReadAsync(employmentId, year, log: true, cancellationToken).ConfigureAwait(false);
        return problem ?? new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = view!.EmploymentId, employeeNo = view.EmployeeNo, name = view.Name, year = view.Year, currencyCode = view.CurrencyCode, from = view.From, to = view.To, sections = view.Parts,
        });
    }

    public async Task<PeopleResult> StatementFileAsync(Guid employmentId, int year, string? language, CancellationToken cancellationToken)
    {
        var (view, problem) = await reader.ReadAsync(employmentId, year, log: false, cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return problem;
        }

        var lang = string.Equals(language, "ur", StringComparison.OrdinalIgnoreCase) ? "ur" : "en";
        var template = await templates.FindActiveAsync(RewardsStatementReader.TemplateCode, lang, RewardsStatementReader.EntityType, view!.CompanyId, cancellationToken).ConfigureAwait(false);
        if (template is null || template.ActiveVersionId is null)
        {
            return PeopleResult.Conflict(TemplateMissing);
        }

        TemplatePreview preview;
        reader.Use(employmentId, year);
        try
        {
            preview = await templates.RenderAsync(template.Id, RewardsTemplateData.OwnerOf(employmentId, year), cancellationToken).ConfigureAwait(false);
        }
        catch (TemplateDocumentException ex)
        {
            return PeopleResult.Conflict(ex.ErrorKey);
        }

        if (preview.Pdf is null)
        {
            return PeopleResult.Conflict(TemplateMissing);
        }

        await accessLog.RecordAsync("hrm.pay_results", view.CompanyId, ["gross", "net"], "export", 1, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new RewardsFile(preview.Pdf, "total-rewards-" + view.EmployeeNo + "-" + year.ToString(CultureInfo.InvariantCulture) + ".pdf"));
    }

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(FundPermissions.RewardsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = await scope.ApplyActionAsync(db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId), EmploymentAccess.Scope, FundPermissions.RewardsRead, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderBy(e => e.EmployeeNo).Select(e => new { e.Id, e.EmployeeNo, e.CompanyId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var years = await (from r in db.Set<PayResult>().AsNoTracking()
                           join e in db.Set<Employment>().AsNoTracking() on r.EmploymentId equals e.Id
                           where e.UserRef == actor.UserId
                           select r.TaxYear).Distinct().OrderByDescending(y => y).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { employments = rows, years });
    }
}

/// <summary>
/// The template data of a total rewards statement (kernel template mechanism, entity type <c>hrm.total_rewards</c>, kind <c>report</c>, code <c>total_rewards</c>): an owner is the employment and the year
/// together (a statement is not a stored record, so the owner id is derived from both). Loaded through <see cref="RewardsStatementReader"/>, so permission, scope and salary class are the endpoint's.
/// </summary>
internal sealed class RewardsTemplateData(RewardsStatementReader reader, IOrgStructure org) : ITemplateDataProvider
{
    public string EntityType => RewardsStatementReader.EntityType;

    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new("company.name", "text", TemplateFieldClasses.General),
        new("employee.full_name", "text", TemplateFieldClasses.General),
        new("employee.employee_no", "text", TemplateFieldClasses.General),
        new("statement.year", "int", TemplateFieldClasses.General),
        new("statement.currency", "text", TemplateFieldClasses.General),
        new("statement.from", "date", TemplateFieldClasses.General),
        new("statement.to", "date", TemplateFieldClasses.General),
        new("pay.gross", "money", TemplateFieldClasses.Salary),
        new("pay.deductions", "money", TemplateFieldClasses.Salary),
        new("pay.net", "money", TemplateFieldClasses.Salary),
        new("pay.employer_cost", "money", TemplateFieldClasses.Salary),
        new("pay.periods", "int", TemplateFieldClasses.General),
        new("earnings[].name", "text", TemplateFieldClasses.General),
        new("earnings[].name_ur", "text", TemplateFieldClasses.General),
        new("earnings[].amount", "money", TemplateFieldClasses.Salary),
        new("employer[].name", "text", TemplateFieldClasses.General),
        new("employer[].name_ur", "text", TemplateFieldClasses.General),
        new("employer[].amount", "money", TemplateFieldClasses.Salary),
        new("benefits[].name", "text", TemplateFieldClasses.General),
        new("benefits[].name_ur", "text", TemplateFieldClasses.General),
        new("benefits[].employer_premium", "money", TemplateFieldClasses.Salary),
        new("benefits[].employee_premium", "money", TemplateFieldClasses.Salary),
        new("fund[].scheme", "text", TemplateFieldClasses.General),
        new("fund[].employee", "money", TemplateFieldClasses.Salary),
        new("fund[].employer", "money", TemplateFieldClasses.Salary),
        new("fund[].profit", "money", TemplateFieldClasses.Salary),
        new("fund[].closing", "money", TemplateFieldClasses.Salary),
        new("liabilities[].kind", "text", TemplateFieldClasses.General),
        new("liabilities[].balance", "money", TemplateFieldClasses.Salary),
    ];

    /// <summary>The owner id a statement is rendered under: the employment id with the year folded in (never stored; the template service passes it back to the provider).</summary>
    public static Guid OwnerOf(Guid employmentId, int year)
    {
        Span<byte> bytes = stackalloc byte[16];
        employmentId.TryWriteBytes(bytes);
        var y = BitConverter.GetBytes(year);
        for (var i = 0; i < 4; i++) { bytes[12 + i] ^= y[i]; }
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
        return new Guid(bytes);
    }

    public async Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (reader.InUse is not { } use || OwnerOf(use.Employment, use.Year) != ownerId)
        {
            return null; // a statement is rendered only by the service, after its own checks
        }

        var (view, problem) = await reader.ReadAsync(use.Employment, use.Year, log: false, cancellationToken).ConfigureAwait(false);
        if (view is null || problem is not null)
        {
            return null;
        }

        var companies = await org.FindAsync(OrgRecordKind.Company, [view.CompanyId], cancellationToken).ConfigureAwait(false);
        var pay = (IReadOnlyDictionary<string, object?>)view.Parts["pay"]!;
        static Dictionary<string, object?> Map(params (string Key, object? Value)[] items) => items.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        static DateTime? Date(DateOnly? d) => d?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["company"] = Map(("name", companies.Count > 0 && companies[0].Name.TryGetValue("en", out var en) ? en : string.Empty)),
            ["employee"] = Map(("full_name", view.Name), ("employee_no", view.EmployeeNo)),
            ["statement"] = Map(("year", view.Year), ("currency", view.CurrencyCode), ("from", Date(view.From)), ("to", Date(view.To))),
            ["pay"] = Map(("gross", pay["gross"]), ("deductions", pay["deductions"]), ("net", pay["net"]), ("employer_cost", pay["employer_cost"]), ("periods", pay["periods"])),
            ["earnings"] = pay["earnings"],
            ["employer"] = pay["employer_lines"],
            ["benefits"] = view.Parts["benefits"],
            ["fund"] = view.Parts["provident_fund"],
            ["liabilities"] = view.Parts["liabilities"],
        };
        return new TemplateData(view.CompanyId, values);
    }
}

/// <summary>The balance of an employee's fund accounts on a date for the final settlement and the clearance (slice S1.44b; the contract <see cref="IProvidentFundBalances"/>): no permission or scope, the caller checks.</summary>
internal sealed class ProvidentFundBalances(HrmDbContext db) : IProvidentFundBalances
{
    public async Task<IReadOnlyList<FundBalance>> ForAsync(IReadOnlyCollection<Guid> employmentIds, DateOnly asOf, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(employmentIds);
        var ids = employmentIds.ToList();
        var accounts = await db.Set<ProvidentFundAccount>().AsNoTracking().Where(a => ids.Contains(a.EmploymentId)).OrderBy(a => a.EmploymentId).ThenBy(a => a.SchemeCode).ToListAsync(cancellationToken).ConfigureAwait(false);
        var accountIds = accounts.Select(a => a.Id).ToList();
        var sums = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => accountIds.Contains(t.AccountId) && t.EntryDate <= asOf).GroupBy(t => t.AccountId)
            .Select(g => new { Id = g.Key, Sum = g.Sum(t => t.Amount) }).ToDictionaryAsync(x => x.Id, x => x.Sum, cancellationToken).ConfigureAwait(false);
        return [.. accounts.Select(a => new FundBalance(a.EmploymentId, a.Id, a.SchemeCode, a.CurrencyCode, sums.GetValueOrDefault(a.Id), a.Status))];
    }
}
