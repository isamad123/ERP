using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Checklists;
using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Contracts.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Checklists;

/// <summary>
/// The daily job <c>hrm.checklist_reminders</c> (slice S1.25a Build item 3; FR-HRM-ONB-01): an open item of an open checklist reminds its owner at the days before its due date that the setting
/// <c>hrm.onb.reminder_days</c> lists and on the day itself, and HR is told once when it is overdue. Each stage goes once for an item (the item keeps the last stage sent); an item met late gets the
/// nearest stage only. The owner is the user, the employee or line manager by their link, or the holders of the item's role. Reminders continue until the item is closed; only current employments
/// are reminded about. The change log names the job actor.
/// </summary>
internal sealed class ChecklistReminderJob(IClock clock) : IJobHandler
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    public string Code => ChecklistEvents.RemindersJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var roles = job.Services.GetRequiredService<IRoleDirectory>();
        var roleCodes = new Dictionary<Guid, string?>();
        var horizon = DateOnly.FromDateTime(context.Now.UtcDateTime).AddDays(92);
        var (reminders, overdue) = (0, 0);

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
                var query = db.Set<ChecklistItem>().Where(i => i.Status == ChecklistStatuses.Pending && i.DueDate <= horizon
                    && db.Set<Checklist>().Any(c => c.Id == i.ChecklistId && c.Status == ChecklistStatuses.Open));
                if (start is { } cursor)
                {
                    query = query.Where(i => i.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(i => i.Id).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                var checklistIds = page.Select(i => i.ChecklistId).Distinct().ToList();
                var checklists = await db.Set<Checklist>().AsNoTracking().Where(c => checklistIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
                var employmentIds = checklists.Values.Select(c => c.EmploymentId).Distinct().ToList();
                var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
                var leadsOf = new Dictionary<Guid, IReadOnlyList<int>>();
                foreach (var item in page)
                {
                    after = item.Id;
                    var checklist = checklists[item.ChecklistId];
                    if (!employments.TryGetValue(checklist.EmploymentId, out var employment) || (!CurrentStatuses.Contains(employment.Status) && checklist.Kind != ChecklistStatuses.Offboarding))
                    {
                        continue;
                    }

                    if (!leadsOf.TryGetValue(checklist.CompanyId, out var leads))
                    {
                        leadsOf[checklist.CompanyId] = leads = ChecklistRules.Leads(await context.ListSettingAsync(HrmSettingKeys.HrmOnbReminderDays, checklist.CompanyId, ct).ConfigureAwait(false));
                    }

                    var today = await context.TodayAsync(applier, checklist.CompanyId, ct).ConfigureAwait(false);
                    var stage = ChecklistRules.StageOn(item.DueDate, today, leads);
                    if (!ChecklistRules.IsNew(stage, item.ReminderStage, leads))
                    {
                        continue;
                    }

                    var title = ChecklistTemplateService.TextFrom(item.TitleI18n);
                    var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["item_id"] = item.Id,
                        ["checklist_id"] = checklist.Id,
                        ["employment_id"] = employment.Id,
                        ["company_id"] = checklist.CompanyId,
                        ["employee_no"] = employment.EmployeeNo,
                        ["checklist_kind"] = checklist.Kind,
                        ["task_title"] = ChecklistRules.TitleIn(title, "en"),
                        ["due_date"] = item.DueDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    };
                    if (stage == "overdue")
                    {
                        payload["link"] = $"/people/onboarding?checklist={checklist.Id}";
                        applier.RaiseFor(ChecklistEvents.Overdue, ChecklistEvents.ItemAggregateType, item.Id, context.Now, context.Actor, payload);
                        overdue++;
                    }
                    else
                    {
                        Guid? user = item.OwnerUserId ?? (item.OwnerKind == ChecklistOwnerKinds.Employee ? employment.UserRef
                            : item.OwnerKind == ChecklistOwnerKinds.Manager ? await DocumentJobContext.ManagerUserAsync(db, employment.Id, today, ct).ConfigureAwait(false) : null);
                        string[] codes = [];
                        if (item.OwnerUserId is null && item.OwnerRoleId is { } role)
                        {
                            if (!roleCodes.TryGetValue(role, out var code))
                            {
                                roleCodes[role] = code = await roles.CodeOfActiveAsync(role, null, ct).ConfigureAwait(false);
                            }

                            codes = code is null ? [] : [code.ToLowerInvariant()];
                        }

                        if (user is not null || codes.Length > 0)
                        {
                            payload["owner_user_id"] = user;
                            payload["role_codes"] = codes;
                            payload["link"] = "/me/tasks";
                            applier.RaiseFor(ChecklistEvents.Reminder, ChecklistEvents.ItemAggregateType, item.Id, context.Now, context.Actor, payload);
                            reminders++;
                        }
                    }

                    item.ReminderStage = stage;
                    item.RemindedOn = today;
                    EmploymentApplier.Bump(item, context.Now, context.Actor);
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            if (read < DocumentJobContext.Chunk)
            {
                break;
            }
        }

        await job.LogAsync("info", $"{reminders} checklist task reminders and {overdue} overdue notices raised.", cancellationToken).ConfigureAwait(false);
    }
}
