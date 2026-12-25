using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.EarlySalary;

/// <summary>One line of the projected month in a stored trace.</summary>
internal sealed record EarlySlipLine(Guid ComponentId, string Kind, decimal Amount);

/// <summary>The provisional projection of an early result, as its trace keeps it.</summary>
internal sealed record EarlySlipRelease(DateOnly ReleaseDate, DateOnly ProjectedFrom, int AssumedDays, decimal Gross, decimal Deductions, decimal Net, IReadOnlyList<EarlySlipLine> Lines);

/// <summary>What a result's trace says about early salary: the projection of an early result, or what a month's result took off and carries forward.</summary>
internal sealed record EarlySlip(EarlySlipRelease? Release, IReadOnlyList<EarlyTaken> Taken);

/// <summary>Small reads of early salary shared by the payment batches, the journal's date and the payslips (slice S1.82a, CR-201).</summary>
internal static class EarlySalaryReads
{
    /// <summary>The release date of an early salary run (one date per run); null for every other run.</summary>
    public static async Task<DateOnly?> ReleaseDateAsync(HrmDbContext db, Guid runId, CancellationToken ct) =>
        await db.Set<EarlySalaryRelease>().AsNoTracking().Where(r => r.PayRunId == runId).Select(r => (DateOnly?)r.ReleaseDate).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    /// <summary>The day a run's payments are made on unless the request says otherwise: the release date of an early salary run, else the period's payment date.</summary>
    public static async Task<DateOnly> PaymentDayAsync(HrmDbContext db, PayRun run, PayPeriod period, CancellationToken ct) =>
        (run.Kind == PayRunKinds.EarlySalary ? await ReleaseDateAsync(db, run.Id, ct).ConfigureAwait(false) : null) ?? period.PaymentDate;

    /// <summary>The release dates of the early runs named.</summary>
    public static async Task<Dictionary<Guid, DateOnly>> ReleaseDatesAsync(HrmDbContext db, IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        var ids = runIds.Distinct().ToList();
        return ids.Count == 0 ? [] : await db.Set<EarlySalaryRelease>().AsNoTracking().Where(r => ids.Contains(r.PayRunId)).GroupBy(r => r.PayRunId).Select(g => new { g.Key, Day = g.Min(r => r.ReleaseDate) })
            .ToDictionaryAsync(x => x.Key, x => x.Day, ct).ConfigureAwait(false);
    }

    /// <summary>Whether the early slip shows the provisional income tax (setting <c>hrm.pay.early_slip_show_provisional_tax</c>, on unless the company switched it off; R-2107).</summary>
    public static async Task<bool> ShowsTaxAsync(ISettings settings, Guid companyId, CancellationToken ct) =>
        (await settings.GetAsync(HrmSettingKeys.HrmPayEarlySlipShowProvisionalTax, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value.ValueKind != JsonValueKind.False;

    /// <summary>The components whose version in force at the period's end carries the income tax flag.</summary>
    public static async Task<HashSet<Guid>> TaxComponentsAsync(HrmDbContext db, List<Guid> componentIds, Guid payPeriodId, CancellationToken ct)
    {
        var end = await db.Set<PayPeriod>().AsNoTracking().Where(p => p.Id == payPeriodId).Select(p => p.EndDate).FirstAsync(ct).ConfigureAwait(false);
        var versions = await db.Set<PayComponentVersion>().AsNoTracking().Where(v => componentIds.Contains(v.ComponentId) && v.ValidFrom <= end && (v.ValidTo == null || v.ValidTo > end))
            .Select(v => new { v.ComponentId, v.StatutoryFlags }).ToListAsync(ct).ConfigureAwait(false);
        return [.. versions.Where(v => v.StatutoryFlags.RootElement.ValueKind == JsonValueKind.Object && v.StatutoryFlags.RootElement.TryGetProperty(TaxCalculation.IncomeTaxFlag, out var on) && on.ValueKind == JsonValueKind.True)
            .Select(v => v.ComponentId)];
    }

    /// <summary>What the result's trace says about early salary; null when the result has nothing to do with it.</summary>
    public static async Task<EarlySlip?> TraceAsync(HrmDbContext db, Guid resultId, CancellationToken ct)
    {
        var stored = await db.Set<PayTrace>().AsNoTracking().Where(t => t.ResultId == resultId).Select(t => t.Trace).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }

        var trace = stored.RootElement;
        var taken = EarlySalaryLedger.TakenOf(trace);
        if (!trace.TryGetProperty("earlySalary", out var early))
        {
            return taken.Count == 0 ? null : new EarlySlip(null, taken);
        }

        var projection = early.GetProperty("projection");
        return new EarlySlip(new EarlySlipRelease(Day(early, "releaseDate"), Day(early, "projectedFrom"), early.GetProperty("assumedDays").GetArrayLength(), projection.GetProperty("gross").GetDecimal(),
            projection.GetProperty("deductions").GetDecimal(), projection.GetProperty("net").GetDecimal(),
            [.. projection.GetProperty("lines").EnumerateArray().Select(l => new EarlySlipLine(l.GetProperty("componentId").GetGuid(), l.GetProperty("kind").GetString()!, l.GetProperty("amount").GetDecimal()))]), taken);
    }

    private static DateOnly Day(JsonElement e, string name) => DateOnly.ParseExact(e.GetProperty(name).GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
