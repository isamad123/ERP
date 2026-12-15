using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Privacy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// The daily job <c>hrm.task_evidence_purge</c> (slice S1.67b item 15; FR-HRM-TFA-63, -44, GHR-05; R-1056): the evidence files of a closed task (photographs, documents,
/// signatures; not the assigner's reference documents) are destroyed once <c>hrm.tfa.evidence_retention_months</c> of the task's company, or the task type's own period when it
/// names one, have passed since the task was closed. Neither period has a default: with none set nothing is destroyed. The task's own protection (the hold the submission put on
/// its files, S1.67a review M3) is released first, and then the files go through the privacy file contract, which leaves every file under a hold a person set. The task's history,
/// submissions and check results stay; a destroyed file shows as removed. Each task is on its own, so one failure is logged and the rest still run.
/// </summary>
internal sealed class TaskEvidencePurgeJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.task_evidence_purge";
    private const int Chunk = 100;
    private static readonly string[] EvidenceKinds = [TaskNames.EvidencePhoto, TaskNames.EvidenceDocument, TaskNames.Signature];

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var ct = cancellationToken;
        var context = new DocumentJobContext(job, clock);
        var personal = job.Services.GetRequiredService<IPersonalFiles>();
        var record = job.Services.GetRequiredService<IRecordFiles>();
        var (reader, _) = context.OpenReader();
        List<WorkTask> closed;
        Dictionary<Guid, int?> typeMonths;
        await using (reader)
        {
            closed = await reader.Set<WorkTask>().AsNoTracking().Where(t => t.Status == TaskStatuses.Closed && t.ClosedAt != null).OrderBy(t => t.Id).ToListAsync(ct).ConfigureAwait(false);
            var typeIds = closed.Select(t => t.TypeId).Distinct().ToList();
            typeMonths = await reader.Set<TaskType>().AsNoTracking().Where(x => typeIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.EvidenceRetentionMonths, ct).ConfigureAwait(false);
        }

        var months = new Dictionary<Guid, int>();
        var (tasks, destroyed, failures) = (0, 0, new List<string>());
        foreach (var task in closed)
        {
            if (!months.TryGetValue(task.CompanyId, out var setting))
            {
                var value = await context.SettingAsync(HrmSettingKeys.HrmTfaEvidenceRetentionMonths, task.CompanyId, ct).ConfigureAwait(false);
                months[task.CompanyId] = setting = value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
            }

            var period = typeMonths.GetValueOrDefault(task.TypeId) is { } own and > 0 ? own : setting;
            if (period <= 0 || task.ClosedAt!.Value.AddMonths(period) > context.Now)
            {
                continue;
            }

            try
            {
                var files = (await personal.ListAsync([task.Id], [], ct).ConfigureAwait(false)).Where(f => f.OwnerType == TaskNames.OwnerType && f.DocumentType is { } kind && EvidenceKinds.Contains(kind)).Select(f => f.Id).ToList();
                if (files.Count == 0)
                {
                    continue;
                }

                await job.CommitChunkAsync(async (connection, transaction, c) =>
                    await record.ReleaseHoldAsync(files, TaskNames.OwnerType + "/" + task.Id.ToString("D") + "/", transaction, c).ConfigureAwait(false), null, null, ct).ConfigureAwait(false);
                var gone = await personal.DestroyAsync(files, "task evidence retention (" + period.ToString(System.Globalization.CultureInfo.InvariantCulture) + " months)", context.Actor, ct).ConfigureAwait(false);
                if (gone.Count > 0)
                {
                    await job.CommitChunkAsync(async (connection, transaction, c) =>
                    {
                        var (db, _) = context.Open(connection);
                        await using var _2 = db;
                        await db.Database.UseTransactionAsync(transaction, c).ConfigureAwait(false);
                        var row = await db.Set<WorkTask>().FirstAsync(t => t.Id == task.Id, c).ConfigureAwait(false);
                        TaskHistory.Add(db, row, "evidence", null, context.Now, context.Now, context.Now, details: new { purged = gone.Count, retention_months = period });
                        await db.SaveChangesAsync(c).ConfigureAwait(false);
                    }, null, null, ct).ConfigureAwait(false);
                    destroyed += gone.Count;
                    tasks++;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failures.Add(task.TaskNo + ": " + e.GetType().Name);
            }
        }

        await job.LogAsync("info", $"task evidence files destroyed: {destroyed} of {tasks} tasks", ct).ConfigureAwait(false);
        if (failures.Count > 0)
        {
            throw new InvalidOperationException("task evidence purge failed for " + string.Join(", ", failures.Take(20)));
        }
    }
}
