using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Contracts.Compliance;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// The daily job <c>hrm.compliance_daily</c> (slice S1.46a Build item 1; FR-HRM-CPL-01): makes the tasks of every active obligation up to <c>hrm.cpl.ahead_days</c> ahead, moves each open task to the status
/// its due date calls for (upcoming, due, overdue) on the company's own date, and raises the reminders: <c>hrm.compliance.due</c> at each lead day of the obligation and on the due date for the task's owner
/// (the person it is given to, else the holders of the obligation's role), and <c>hrm.compliance.overdue</c> once when it has passed, for HR and the owner. Each stage goes once for a task (the task keeps
/// the last stage sent); a task met late gets the nearest stage only. The job changes no filed task. The change log names the job actor.
/// </summary>
internal sealed class ComplianceDailyJob(IClock clock) : IJobHandler
{
    public string Code => ComplianceEvents.DailyJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var roles = job.Services.GetRequiredService<IRoleDirectory>();
        var roleCodes = new Dictionary<Guid, string?>();
        var made = 0;

        // 1. tasks of every active obligation
        Guid? after = null;
        while (true)
        {
            var read = 0;
            var start = after;
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var query = db.Set<ComplianceObligation>().Where(o => o.IsActive);
                if (start is { } cursor)
                {
                    query = query.Where(o => o.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(o => o.Id).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                foreach (var obligation in page)
                {
                    after = obligation.Id;
                    var today = await context.TodayAsync(applier, obligation.CompanyId, ct).ConfigureAwait(false);
                    var setting = await context.SettingAsync(HrmSettingKeys.HrmCplAheadDays, obligation.CompanyId, ct).ConfigureAwait(false);
                    made += await ComplianceTaskGenerator.GenerateAsync(db, obligation, today, setting.ValueKind == JsonValueKind.Number ? setting.GetInt32() : 90, context.Now, context.Actor, ct).ConfigureAwait(false);
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            if (read < DocumentJobContext.Chunk)
            {
                break;
            }
        }

        // 2. status and reminders of open tasks
        var (reminders, overdue) = (0, 0);
        after = null;
        while (true)
        {
            var read = 0;
            var start = after;
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var query = db.Set<ComplianceTask>().Where(t => t.Status == ComplianceStatuses.Upcoming || t.Status == ComplianceStatuses.Due || t.Status == ComplianceStatuses.Overdue);
                if (start is { } cursor)
                {
                    query = query.Where(t => t.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(t => t.Id).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                var ids = page.Select(t => t.ObligationId).Distinct().ToList();
                var obligations = await db.Set<ComplianceObligation>().AsNoTracking().Where(o => ids.Contains(o.Id)).ToDictionaryAsync(o => o.Id, ct).ConfigureAwait(false);
                foreach (var task in page)
                {
                    after = task.Id;
                    var obligation = obligations[task.ObligationId];
                    var leads = ComplianceTaskGenerator.LeadsOf(obligation);
                    var today = await context.TodayAsync(applier, task.CompanyId, ct).ConfigureAwait(false);
                    var changed = false;
                    var status = ComplianceRules.StatusOn(task.DueDate, today, leads);
                    if (status != task.Status)
                    {
                        task.Status = status;
                        changed = true;
                    }

                    var stage = ComplianceRules.StageOn(task.DueDate, today, leads);
                    if (obligation.IsActive && ComplianceRules.IsNew(stage, task.ReminderStage, leads))
                    {
                        string[] codes = [];
                        if (task.OwnerUserId is null && obligation.OwnerRoleId is { } role)
                        {
                            if (!roleCodes.TryGetValue(role, out var code))
                            {
                                roleCodes[role] = code = await roles.CodeOfActiveAsync(role, null, ct).ConfigureAwait(false);
                            }

                            codes = code is null ? [] : [code.ToLowerInvariant()];
                        }

                        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["task_id"] = task.Id,
                            ["obligation_id"] = obligation.Id,
                            ["company_id"] = task.CompanyId,
                            ["obligation_code"] = obligation.Code,
                            ["obligation_name"] = Name(obligation),
                            ["authority"] = obligation.Authority,
                            ["period_label"] = task.PeriodLabel,
                            ["due_date"] = task.DueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            ["owner_user_id"] = task.OwnerUserId,
                            ["role_codes"] = codes,
                            ["link"] = $"/payroll/compliance?task={task.Id}",
                        };
                        applier.RaiseFor(stage == "overdue" ? ComplianceEvents.Overdue : ComplianceEvents.Due, ComplianceEvents.TaskAggregateType, task.Id, context.Now, context.Actor, payload);
                        if (stage == "overdue")
                        {
                            overdue++;
                        }
                        else
                        {
                            reminders++;
                        }

                        task.ReminderStage = stage;
                        task.RemindedOn = today;
                        changed = true;
                    }

                    if (changed)
                    {
                        EmploymentApplier.Bump(task, context.Now, context.Actor);
                    }
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            if (read < DocumentJobContext.Chunk)
            {
                break;
            }
        }

        await job.LogAsync("info", $"{made} compliance tasks made, {reminders} reminders and {overdue} overdue notices raised.", cancellationToken).ConfigureAwait(false);
    }

    private static string Name(ComplianceObligation o) =>
        ComplianceService.Names(o.NameI18n) is var names && names.TryGetValue("en", out var en) ? en : names.Values.FirstOrDefault() ?? o.Code;
}
