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
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>One entry of a statement; the amount is null for a reader without the salary class (they never see it).</summary>
internal sealed record FundEntryRow(Guid Id, DateOnly Date, string Kind, decimal? Amount, string? Reference);

/// <summary>An account's statement for a range as the readers and the template see it.</summary>
internal sealed record FundStatementView(
    Guid AccountId, Guid CompanyId, Guid EmploymentId, string EmployeeNo, string Name, string SchemeCode, string CurrencyCode, string Status, DateOnly From, DateOnly To,
    bool MoneyVisible, decimal? Opening, decimal? Closing, IReadOnlyList<FundEntryRow> Entries, IReadOnlyList<FundKindTotal> Totals);

/// <summary>
/// Reads an account's statement for a range (slice S1.44b Build item 5; FR-HRM-CMP-04, GHR-06): the account must be inside the caller's data scope (an employee's own account, by the scope of their own
/// employment, or a role's company scope), the caller needs the ledger read permission, and only a reader with the salary class on the ledger's amount sees money (everybody else gets the account, no figures).
/// Closing is always opening plus the entries of the range (the rules' invariant). The same reader serves the endpoint and the statement template, so a document shows nothing the screen would not.
/// </summary>
internal sealed class FundStatementReader(
    HrmDbContext db,
    IClock clock,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    EmploymentApplier applier)
{
    public const string EntityType = "hrm.provident_fund_accounts";

    /// <summary>The code of the statement's template (one per language).</summary>
    public const string TemplateCode = "pf_statement";
    public const string RangeInvalid = "errors.hrm.fund.range_invalid";

    private static readonly string[] AmountFields = ["amount"];
    private DateOnly? _from;
    private DateOnly? _to;

    /// <summary>The range the next template rendering of this scope uses (the document is rendered by the template service, which only passes the account).</summary>
    public void Use(DateOnly? from, DateOnly? to)
    {
        _from = from;
        _to = to;
    }

    public async Task<(FundStatementView? View, PeopleResult? Problem)> ReadAsync(Guid accountId, DateOnly? from, DateOnly? to, bool log, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(FundPermissions.AccountsRead, ct).ConfigureAwait(false) || !await permissions.HasPermissionAsync(FundPermissions.LedgerRead, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden());
        }

        var source = new DbContextScopeSource(db);
        var account = await db.Set<ProvidentFundAccount>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, ct).ConfigureAwait(false);
        if (account is null || !await scope.AllowsAsync(account, ProvidentFundAccountAccess.Scope, "read", source, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        var today = await applier.TodayAsync(account!.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var start = from ?? new DateOnly(today.Year, 1, 1);
        var end = to ?? today;
        if (end < start)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["to"] = [RangeInvalid] }));
        }

        var who = await (from e in db.Set<Employment>().AsNoTracking()
                         join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                         where e.Id == account.EmploymentId
                         select new { e.EmployeeNo, Person = p }).FirstAsync(ct).ConfigureAwait(false);
        var plan = await fields.PlanAsync(ProvidentFundLedgerAccess.Fields, ProvidentFundLedgerAccess.Scope, "read", source, ct).ConfigureAwait(false);
        var level = (await plan.ResolveAsync([new ProvidentFundLedger { CompanyId = account.CompanyId }], source, ct).ConfigureAwait(false))[0].Of("amount");
        var visible = level != FieldAccessLevel.Hidden;
        FundStatement? statement = null;
        if (visible)
        {
            var rows = await db.Set<ProvidentFundLedger>().AsNoTracking().Where(t => t.AccountId == account.Id && t.EntryDate <= end).OrderBy(t => t.EntryDate).ThenBy(t => t.Id).ToListAsync(ct).ConfigureAwait(false);
            statement = FundRules.Statement([.. rows.Select(t => new FundEntryView(t.Id, t.EntryDate, t.Kind, t.Amount, t.Reference))], start, end);
            if (log)
            {
                await accessLog.RecordAsync("hrm.provident_fund_ledger", account.CompanyId, AmountFields, "view", statement.Entries.Count + 1, ct).ConfigureAwait(false);
            }
        }

        return (new FundStatementView(account.Id, account.CompanyId, account.EmploymentId, who.EmployeeNo, PersonService.DisplayName(who.Person), account.SchemeCode, account.CurrencyCode, account.Status,
            start, end, visible, statement?.Opening, statement?.Closing,
            statement is null ? [] : [.. statement.Entries.Select(e => new FundEntryRow(e.Id, e.EntryDate, e.Kind, e.Amount, e.Reference))], statement?.Totals ?? []), null);
    }

    /// <summary>The range set by the rendering call (or the default); only the service's call sets it, a template preview of another range falls back to the year to date.</summary>
    internal (DateOnly? From, DateOnly? To) Range => (_from, _to);
}

/// <summary>
/// The template data of an account statement (kernel template mechanism, entity type <c>hrm.provident_fund_accounts</c>, kind <c>report</c>, code <c>pf_statement</c>): the person, the scheme, the range, the opening and
/// closing balance, the entries and the totals by kind. Money fields are salary class: the template service needs the salary right to render a template that uses them and logs it. Loaded through
/// <see cref="FundStatementReader"/>, so permission, data scope and field security are the endpoint's.
/// </summary>
internal sealed class FundStatementTemplateData(FundStatementReader reader, IOrgStructure org) : ITemplateDataProvider
{
    public string EntityType => FundStatementReader.EntityType;

    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new("company.name", "text", TemplateFieldClasses.General),
        new("employee.full_name", "text", TemplateFieldClasses.General),
        new("employee.employee_no", "text", TemplateFieldClasses.General),
        new("account.scheme", "text", TemplateFieldClasses.General),
        new("account.currency", "text", TemplateFieldClasses.General),
        new("account.status", "text", TemplateFieldClasses.General),
        new("statement.from", "date", TemplateFieldClasses.General),
        new("statement.to", "date", TemplateFieldClasses.General),
        new("statement.opening", "money", TemplateFieldClasses.Salary),
        new("statement.closing", "money", TemplateFieldClasses.Salary),
        new("entries[].date", "date", TemplateFieldClasses.General),
        new("entries[].kind", "text", TemplateFieldClasses.General),
        new("entries[].amount", "money", TemplateFieldClasses.Salary),
        new("entries[].reference", "text", TemplateFieldClasses.General),
        new("totals[].kind", "text", TemplateFieldClasses.General),
        new("totals[].amount", "money", TemplateFieldClasses.Salary),
    ];

    public async Task<TemplateData?> LoadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var (from, to) = reader.Range;
        var (view, problem) = await reader.ReadAsync(ownerId, from, to, log: false, cancellationToken).ConfigureAwait(false);
        if (view is null || problem is not null || !view.MoneyVisible)
        {
            return null;
        }

        var companies = await org.FindAsync(OrgRecordKind.Company, [view.CompanyId], cancellationToken).ConfigureAwait(false);
        static Dictionary<string, object?> Map(params (string Key, object? Value)[] items) => items.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["company"] = Map(("name", companies.Count > 0 && companies[0].Name.TryGetValue("en", out var en) ? en : string.Empty)),
            ["employee"] = Map(("full_name", view.Name), ("employee_no", view.EmployeeNo)),
            ["account"] = Map(("scheme", view.SchemeCode), ("currency", view.CurrencyCode), ("status", view.Status)),
            ["statement"] = Map(("from", Date(view.From)), ("to", Date(view.To)), ("opening", view.Opening), ("closing", view.Closing)),
            ["entries"] = view.Entries.Select(e => (object?)Map(("date", Date(e.Date)), ("kind", e.Kind), ("amount", e.Amount), ("reference", e.Reference))).ToList(),
            ["totals"] = view.Totals.Select(t => (object?)Map(("kind", t.Kind), ("amount", t.Amount))).ToList(),
        };
        return new TemplateData(view.CompanyId, values);
    }

    private static DateTime Date(DateOnly d) => d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}
