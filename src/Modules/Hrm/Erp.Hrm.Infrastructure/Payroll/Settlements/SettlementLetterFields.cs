using System.Globalization;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Settlements;

/// <summary>
/// The merge fields of the settlement statement and the full-and-final letter (slice S1.43 Build item 4, ruling Q5): the settlement of the employment that is not cancelled, its
/// run's result (gross, deductions, net) and its lines by kind. Every amount is salary class (a letter type that declares one is a salary letter, FR-HRM-DOC-08). Amounts are
/// written as plain decimal text with two places; the template shows the currency.
/// </summary>
internal sealed class SettlementLetterFields(HrmDbContext db) : ILetterFieldSource
{
    private const string Prefix = SettlementLetterCatalog.Prefix;

    public IReadOnlyList<TemplateFieldDefinition> Fields => SettlementLetterCatalog.Fields;

    public async Task<IReadOnlyDictionary<string, object?>> ValuesAsync(LetterFieldRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (employmentId, paths) = (request.EmploymentId, request.Paths);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!paths.Any(p => p.StartsWith(Prefix, StringComparison.Ordinal)))
        {
            return values;
        }

        var row = await db.Set<FinalSettlement>().AsNoTracking().FirstOrDefaultAsync(s => s.EmploymentId == employmentId && s.Status != SettlementStatuses.Cancelled, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return values;
        }

        var run = row.PayRunId is { } r ? await db.Set<PayRun>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == r, cancellationToken).ConfigureAwait(false) : null;
        var result = run is null ? null : await db.Set<PayResult>().AsNoTracking().FirstOrDefaultAsync(x => x.PayRunId == run.Id && x.EmploymentId == employmentId, cancellationToken).ConfigureAwait(false);
        // Review S1.43 finding 12: a line recovers when its component is a deduction (a bonus pays, a bond recovers; a tax adjustment or "other" line goes either way).
        var lines = await (from l in db.Set<FinalSettlementLine>().AsNoTracking()
                           where l.SettlementId == row.Id
                           select new { l.Kind, l.Amount, Recovers = db.Set<PayComponent>().Any(c => c.Id == l.ComponentId && c.Kind == "deduction") }).ToListAsync(cancellationToken).ConfigureAwait(false);
        decimal Sum(params string[] kinds) => lines.Where(l => kinds.Contains(l.Kind)).Sum(l => l.Amount);

        values[Prefix + "last_working_day"] = row.LastWorkingDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        values[Prefix + "separation_kind"] = row.SeparationKind;
        values[Prefix + "run_no"] = run?.RunNo;
        values[Prefix + "currency"] = row.CurrencyCode;
        values[Prefix + "gross"] = Text(result?.Gross);
        values[Prefix + "deductions"] = Text(result?.Deductions);
        values[Prefix + "net_amount"] = Text(row.NetAmount ?? result?.Net);
        values[Prefix + "gratuity"] = Text(Sum("gratuity"));
        values[Prefix + "leave_encashment"] = Text(Sum("leave_encashment"));
        values[Prefix + "notice_pay"] = Text(Sum("notice_pay"));
        values[Prefix + "notice_recovery"] = Text(Sum("notice_recovery"));
        values[Prefix + "loan_recovery"] = Text(Sum("loan_recovery", "advance_recovery"));
        values[Prefix + "asset_recovery"] = Text(Sum("asset_recovery"));
        string[] others = ["bonus", "tax_adjustment", "pf_payout", "other", "bond_recovery", EarlySalary.EarlySalaryCodes.SettlementLine];
        values[Prefix + "other_payments"] = Text(lines.Where(l => others.Contains(l.Kind) && !l.Recovers).Sum(l => l.Amount));
        values[Prefix + "other_recoveries"] = Text(lines.Where(l => others.Contains(l.Kind) && l.Recovers).Sum(l => l.Amount));
        return values.Where(v => paths.Contains(v.Key)).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
    }

    private static string? Text(decimal? amount) => amount?.ToString("0.00", CultureInfo.InvariantCulture);
}
