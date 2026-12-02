using System.Globalization;
using Erp.Hrm.Application.Letters;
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
    private const string Prefix = "settlement.";

    private static readonly string[] Amounts =
        ["gross", "deductions", "net_amount", "gratuity", "leave_encashment", "notice_pay", "notice_recovery", "loan_recovery", "asset_recovery", "other_lines"];

    public IReadOnlyList<TemplateFieldDefinition> Fields { get; } =
    [
        new(Prefix + "last_working_day", "text", TemplateFieldClasses.General),
        new(Prefix + "separation_kind", "text", TemplateFieldClasses.General),
        new(Prefix + "run_no", "text", TemplateFieldClasses.General),
        new(Prefix + "currency", "text", TemplateFieldClasses.General),
        .. Amounts.Select(a => new TemplateFieldDefinition(Prefix + a, "text", TemplateFieldClasses.Salary)),
    ];

    public async Task<IReadOnlyDictionary<string, object?>> ValuesAsync(Guid employmentId, IReadOnlyCollection<string> paths, DateOnly asOf, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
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
        var lines = await db.Set<FinalSettlementLine>().AsNoTracking().Where(l => l.SettlementId == row.Id).Select(l => new { l.Kind, l.Amount }).ToListAsync(cancellationToken).ConfigureAwait(false);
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
        values[Prefix + "other_lines"] = Text(Sum("bonus", "tax_adjustment", "pf_payout", "other", "bond_recovery"));
        return values.Where(v => paths.Contains(v.Key)).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
    }

    private static string? Text(decimal? amount) => amount?.ToString("0.00", CultureInfo.InvariantCulture);
}
