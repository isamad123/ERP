using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// The job <c>hrm.task_recurrence</c> (hourly; G11, FR-HRM-TFA-08; R-3297): for every active rule whose day has come it queues one run of
/// <c>hrm.task_recurrence_run</c> as the person who set the rule up, and works out the next day. Only the latest due day is made.
/// </summary>
internal sealed class TaskRecurrenceJob(IClock clock) : IJobHandler
{
    public const string JobCode = "hrm.task_recurrence";
    public const string RunCode = "hrm.task_recurrence_run";

    public string Code => JobCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var queue = job.Services.GetRequiredService<IJobRequests>();
        var (reader, _) = context.OpenReader();
        List<(Guid Id, Guid Company)> due;
        await using (reader)
        {
            var rows = await reader.Set<TaskRecurrence>().AsNoTracking().Where(r => r.Status == "active" && r.NextOn != null)
                .Select(r => new { r.Id, r.CompanyId, r.NextOn }).ToListAsync(cancellationToken).ConfigureAwait(false);
            var (dayReader, applier) = context.OpenReader();
            await using var days = dayReader;
            due = [];
            foreach (var r in rows)
            {
                if (r.NextOn <= await context.TodayAsync(applier, r.CompanyId, cancellationToken).ConfigureAwait(false))
                {
                    due.Add((r.Id, r.CompanyId));
                }
            }
        }

        var queued = 0;
        foreach (var (id, company) in due)
        {
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var rule = (await db.Set<TaskRecurrence>().FromSqlInterpolated($"select * from hrm.task_recurrences where id = {id} for update skip locked").ToListAsync(ct).ConfigureAwait(false)).SingleOrDefault();
                var today = await context.TodayAsync(applier, company, ct).ConfigureAwait(false);
                if (rule is not { Status: "active", NextOn: { } next } || next > today)
                {
                    return;
                }

                var weekdays = TaskRecurrenceService.Weekdays(rule);
                var day = TaskRecurrenceRules.Latest(rule.Frequency, weekdays, rule.MonthDay, next, today, rule.EndsOn);
                var parameters = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["recurrence_id"] = rule.Id, ["day"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
                await queue.QueueForOwnerAsync(new JobRequest(RunCode, rule.CompanyId, parameters, rule.OwnerUserId), transaction, ct).ConfigureAwait(false);
                rule.LastOccurrenceOn = day;
                rule.NextOn = TaskRecurrenceRules.Next(rule.Frequency, weekdays, rule.MonthDay, today.AddDays(1), rule.EndsOn);
                EmploymentApplier.Bump(rule, context.Now, context.Actor);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                queued++;
            }, null, null, cancellationToken).ConfigureAwait(false);
        }

        await job.LogAsync("info", $"{queued} repeating task(s) queued.", cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The job <c>hrm.task_recurrence_run</c>: one day of one rule, run as the person who set the rule up (their rights are checked at the start and by every service).</summary>
internal sealed class TaskRecurrenceRunJob : IJobHandler
{
    public string Code => TaskRecurrenceJob.RunCode;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var p = job.Parameters;
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("recurrence_id", out var r) || !r.TryGetGuid(out var recurrence)
            || !p.TryGetProperty("day", out var d) || !DateOnly.TryParseExact(d.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new InvalidOperationException("The run needs the parameters recurrence_id and day.");
        }

        await job.Services.GetRequiredService<ITaskRecurrenceService>().RunAsync(recurrence, day, cancellationToken).ConfigureAwait(false);
    }
}
