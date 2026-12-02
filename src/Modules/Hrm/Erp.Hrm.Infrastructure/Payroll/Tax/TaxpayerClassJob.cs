using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>
/// The daily job <c>hrm.taxpayer_class_daily</c> (slice S1.54 part d, gap G12; CR-126 S1.54d detail d): for every current employment whose tax rule (on the company's date)
/// has a class test and which has no recorded class for that tax year, evaluates and records the class (basis <c>year_start</c>). So the class of a tax year is recorded at
/// its start (or the first day the person or the test is there) and changes only by a declaration decision or payroll's evaluation on demand. A person it cannot evaluate
/// (no compensation, no threshold table) is left without a record: the tax calculation then stops them with the reason, never a guessed class.
/// </summary>
internal sealed class TaxpayerClassJob(IClock clock) : IJobHandler
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    public string Code => CompanyFundNames.ClassJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        Guid? after = null;
        var (recorded, skipped) = (0, 0);
        while (true)
        {
            var read = 0;
            var start = after;
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var evaluator = new TaxpayerClassEvaluator(db, PolicyResolver.For(db, job.Services), clock);
                var query = db.Set<Employment>().AsNoTracking().Where(e => CurrentStatuses.Contains(e.Status));
                if (start is { } cursor)
                {
                    query = query.Where(e => e.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(e => e.Id).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                foreach (var employment in page)
                {
                    after = employment.Id;
                    var today = await context.TodayAsync(applier, employment.CompanyId, ct).ConfigureAwait(false);
                    var (rule, _, _) = await evaluator.RuleOnAsync(employment, today, ct).ConfigureAwait(false);
                    if (rule?.TaxpayerClass is null)
                    {
                        continue;
                    }

                    var taxYear = TaxElections.TaxYearOf(today, rule.TaxYearStartMonth);
                    if (await db.Set<TaxpayerClassRecord>().AnyAsync(r => r.EmploymentId == employment.Id && r.TaxYear == taxYear, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    var (record, _) = await evaluator.EvaluateAsync(employment, today, TaxElections.BasisYearStart, null, context.Actor, ct).ConfigureAwait(false);
                    if (record is null)
                    {
                        skipped++;
                    }
                    else
                    {
                        recorded++;
                    }
                }
            }, null, null, cancellationToken).ConfigureAwait(false);
            if (read < DocumentJobContext.Chunk)
            {
                break;
            }
        }

        await job.LogAsync("info", $"taxpayer classes recorded {recorded}, not evaluable {skipped}", cancellationToken).ConfigureAwait(false);
    }
}
