using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations;

/// <summary>
/// The job <c>hrm.case_intake_check</c> (daily; part G12, B46, R-3645; FR-HRM-ERL-01): a kind of complaint employees may raise, whose intake has nobody left with a current
/// employment, cannot take one in. HR is told, at most once a week for each kind. The notice names the kind only, never a case or a person.
/// </summary>
internal sealed class CaseIntakeCheckJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.case_intake_check";

    public const string EventType = "hrm.case.no_intake";

    private const int AgainAfterDays = 7;

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new Documents.DocumentJobContext(job, clock);
        var told = 0;
        await job.CommitChunkAsync(async (connection, transaction, ct) =>
        {
            var (db, applier) = context.Open(connection);
            await using var __ = db;
            await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
            var types = await db.Set<CaseType>().AsNoTracking().Where(t => t.Status == "active" && t.EmployeeMayRaise).ToListAsync(ct).ConfigureAwait(false);
            var since = context.Now.AddDays(-AgainAfterDays);
            foreach (var type in types)
            {
                var intake = CaseTypeRows.Config(type).Routing.Intake;
                if (await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.UserRef != null && intake.Contains(e.UserRef.Value) && (e.Status == "active" || e.Status == "on_notice"), ct).ConfigureAwait(false)
                    || await db.Set<OutboxMessage>().AsNoTracking().AnyAsync(m => m.EventType == EventType && m.AggregateId == type.Id && m.OccurredAt > since, ct).ConfigureAwait(false))
                {
                    continue;
                }

                applier.RaiseFor(EventType, "hrm.case_type", type.Id, context.Now, context.Actor, new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["company_id"] = type.CompanyId,
                    ["type_name"] = type.NameI18n.RootElement.Clone(),
                    ["link"] = "/people/case-types",
                });
                told++;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, null, null, cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"kinds of complaint with nobody to take them in, told to HR: {told}", cancellationToken).ConfigureAwait(false);
    }
}
