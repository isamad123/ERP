using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Audit;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Exceptions;

/// <summary>The payroll events that override a rule (FR-XM-32) and what their details say (G7, B77, R-3766).</summary>
internal static class PayExceptionEvents
{
    public const string FlagAccepted = "hrm.pay_run.flag_accepted";
    public const string Reopened = "hrm.pay_run.reopened";
    public const string Reversed = "hrm.pay_result.reversed";
    public const string TableCorrected = "hrm.statutory_table.corrected";

    public static IReadOnlyList<string> All { get; } = [FlagAccepted, Reopened, Reversed, TableCorrected];

    /// <summary>The plain words of an event (a localization key).</summary>
    public static string WhatKey(ExceptionEntry e) =>
        e.EventType == TableCorrected && e.Details.TryGetProperty("taken_away", out var gone) && gone.ValueKind == JsonValueKind.True ? "hrm.pay.exception.table_taken_away"
        : "hrm.pay.exception." + e.EventType[(e.EventType.LastIndexOf('.') + 1)..];

    public static Guid? Id(ExceptionEntry e, string name) =>
        e.Details.ValueKind == JsonValueKind.Object && e.Details.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var id) ? id : null;

    public static string? Text(ExceptionEntry e, string name) =>
        e.Details.ValueKind == JsonValueKind.Object && e.Details.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>What each entry is about: the run, the employee (only those <paramref name="numbers"/> knows), or the table and its first day.</summary>
    public static ExceptionAbout Describe(ExceptionEntry e, IReadOnlyDictionary<Guid, Guid> people, IReadOnlyDictionary<Guid, string> numbers)
    {
        var about = new List<string>();
        foreach (var name in new[] { "run_no", "table", "valid_from" })
        {
            if (Text(e, name) is { Length: > 0 } text)
            {
                about.Add(text);
            }
        }

        if (people.TryGetValue(e.Id, out var person) && numbers.TryGetValue(person, out var number))
        {
            about.Add(number);
        }

        return new ExceptionAbout(WhatKey(e), about, e.EventType == FlagAccepted ? Text(e, "flag") : null);
    }

    /// <summary>The employment each entry is about, where there is one (an accepted warning names it, a payslip taken back names its result).</summary>
    public static async Task<Dictionary<Guid, Guid>> PeopleAsync(HrmDbContext db, IReadOnlyList<ExceptionEntry> entries, CancellationToken ct)
    {
        var results = entries.Select(e => Id(e, "result_id")).OfType<Guid>().Distinct().ToList();
        var owners = results.Count == 0 ? [] : await db.Set<PayResult>().AsNoTracking().Where(r => results.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.EmploymentId, ct).ConfigureAwait(false);
        var people = new Dictionary<Guid, Guid>();
        foreach (var e in entries)
        {
            if (Id(e, "employment_id") is { } employment || (Id(e, "result_id") is { } result && owners.TryGetValue(result, out employment)))
            {
                people[e.Id] = employment;
            }
        }

        return people;
    }
}

/// <summary>Payroll's words for the exception report of administrators and auditors, whose right covers all companies: employee numbers, never a name or an amount (G7, R-3766).</summary>
internal sealed class PayExceptionDescriber(HrmDbContext db) : IExceptionDescriber
{
    public IReadOnlyCollection<string> EventTypes => PayExceptionEvents.All;

    public async Task<IReadOnlyDictionary<Guid, ExceptionAbout>> DescribeAsync(IReadOnlyList<ExceptionEntry> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var people = await PayExceptionEvents.PeopleAsync(db, entries, cancellationToken).ConfigureAwait(false);
        var ids = people.Values.Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        return entries.ToDictionary(e => e.Id, e => PayExceptionEvents.Describe(e, people, numbers));
    }
}

/// <summary>
/// The overridden payroll rules of a period for payroll's own people (<c>GET /api/hrm/pay/exceptions</c>; FR-XM-32; G7, B77, R-3766): accepted warnings, runs opened again, payslips taken back and
/// corrected tables, limited to the runs and companies in the caller's scope of the payroll reports. An employee outside the caller's scope of people is not named.
/// </summary>
internal sealed class PayExceptionService(HrmDbContext db, IExceptionLog log, IPermissionChecker permissions, ICallerAccess caller, IDataScopeFilter scope, IClock clock) : IPayExceptionService
{
    private const int Batch = 200;

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ReadAsync(DateTimeOffset? since, DateTimeOffset? until, string? cursor, int limit, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PayslipPermissions.ReportsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        limit = Math.Clamp(limit, 1, Batch);
        since ??= clock.UtcNow.AddDays(-PayExceptionRules.DefaultDays);
        var shown = new List<ExceptionEntry>();
        var after = cursor;
        var more = true;
        try
        {
            // The log knows no company: what the caller may not see is left out here, and reading goes on until the page is full.
            while (more && shown.Count <= limit)
            {
                var batch = await log.ReadAsync(new ExceptionLogQuery(PayExceptionEvents.All, since, until, after, Batch), cancellationToken).ConfigureAwait(false);
                shown.AddRange(await VisibleAsync(batch, cancellationToken).ConfigureAwait(false));
                more = batch.Count == Batch;
                after = batch.Count > 0 ? batch[^1].Position : after;
            }
        }
        catch (ArgumentException ex) when (ex.Message.StartsWith("errors.audit.", StringComparison.Ordinal))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["cursor"] = [ex.Message] });
        }

        var page = shown.Take(limit).ToList();
        var people = await PayExceptionEvents.PeopleAsync(db, page, cancellationToken).ConfigureAwait(false);
        var ids = people.Values.Distinct().ToList();
        var numbers = await (await scope.ApplyAsync(db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)), EmploymentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false))
            .ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            from = since.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            items = page.Select(e =>
            {
                var words = PayExceptionEvents.Describe(e, people, numbers);
                return new
                {
                    id = e.Id, occurredAt = e.OccurredAt, eventType = e.EventType, whatKey = words.WhatKey, about = words.About, flag = words.Flag, decidedByName = e.DecidedByName,
                    requestedByName = e.RequestedBy == e.DecidedBy ? null : e.RequestedByName, reason = e.Reason, payRunId = PayExceptionEvents.Id(e, "pay_run_id"),
                };
            }).ToList(),
            next = shown.Count > limit ? page[^1].Position : null,
        });
    }

    private async Task<IEnumerable<ExceptionEntry>> VisibleAsync(IReadOnlyList<ExceptionEntry> batch, CancellationToken ct)
    {
        var asked = batch.Select(e => PayExceptionEvents.Id(e, "pay_run_id")).OfType<Guid>().Distinct().ToList();
        var runs = (await (await scope.ApplyActionAsync(db.Set<PayRun>().AsNoTracking().Where(r => asked.Contains(r.Id)), PayRunAccess.Scope, PayslipPermissions.ReportsRead, Source, ct).ConfigureAwait(false))
            .Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var companies = new Dictionary<Guid, bool>();
        var visible = new List<ExceptionEntry>();
        foreach (var e in batch)
        {
            if (PayExceptionEvents.Id(e, "pay_run_id") is { } run)
            {
                if (runs.Contains(run))
                {
                    visible.Add(e);
                }

                continue;
            }

            // A corrected table: one of a company for whoever reads that company's reports, one of the whole customer for all companies only.
            var company = PayExceptionEvents.Id(e, "company_id");
            if (!companies.TryGetValue(company ?? Guid.Empty, out var covers))
            {
                companies[company ?? Guid.Empty] = covers = await caller.CoversCompanyAsync(PayslipPermissions.ReportsRead, company, ct).ConfigureAwait(false);
            }

            if (covers)
            {
                visible.Add(e);
            }
        }

        return visible;
    }
}
