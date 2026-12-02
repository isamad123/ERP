using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Engine;

/// <summary>A statutory table version as the calculators freeze it, with the currency of its money rows (null: none; <c>mixed</c>: more than one).</summary>
internal sealed record FrozenStatutoryTable(SnapshotTable Table, string? Currency);

/// <summary>
/// The version of a statutory table in force on a day, the company's own before the tenant-wide one, with its rows (slices S1.36a and S1.37a: the income tax and
/// contribution calculators read tables the same way; the S1.36a lock fixes what they read).
/// </summary>
internal static class StatutoryTableReader
{
    public static async Task<FrozenStatutoryTable?> InForceAsync(HrmDbContext db, Guid company, string code, DateOnly on, CancellationToken ct)
    {
        var head = (await db.Set<StatutoryTable>().AsNoTracking()
                .Where(t => t.Code == code && (t.CompanyId == company || t.CompanyId == null) && t.ValidFrom <= on && (t.ValidTo == null || t.ValidTo > on))
                .ToListAsync(ct).ConfigureAwait(false))
            .OrderBy(t => t.CompanyId == null ? 1 : 0).FirstOrDefault();
        if (head is null)
        {
            return null;
        }

        return await VersionAsync(db, head, ct).ConfigureAwait(false);
    }

    /// <summary>One version of a statutory table with its rows (S1.37b: the impact preview names a version, in force or not).</summary>
    public static async Task<FrozenStatutoryTable> VersionAsync(HrmDbContext db, StatutoryTable head, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(head);
        var rows = await db.Set<StatutoryTableRow>().AsNoTracking().Where(x => x.TableId == head.Id).OrderBy(x => x.Seq).ToListAsync(ct).ConfigureAwait(false);
        var currencies = rows.Select(x => x.CurrencyCode).Where(c => c is not null).Distinct().ToList();
        return new FrozenStatutoryTable(
            new SnapshotTable(head.Code, head.Id, head.ValidFrom, head.Kind, [.. rows.Select(x => new SnapshotTableRow(x.Seq, x.LowerBound, x.UpperBound, x.FixedAmount, x.Rate, x.Key))]),
            currencies.Count == 0 ? null : currencies.Count == 1 ? currencies[0] : "mixed");
    }
}
