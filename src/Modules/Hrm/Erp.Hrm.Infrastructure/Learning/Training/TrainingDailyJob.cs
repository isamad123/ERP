using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Learning;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Documents;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Learning.Training;

/// <summary>
/// The daily job <c>hrm.training_daily</c> (slice S1.50b Build items 5 and 6; FR-HRM-LND-04, LND-05; ruling Q5): for each company with an active rule or an expiring certification,
/// makes the required-training items of its rules (<see cref="TrainingEngine"/>), then reminds. An open item reminds its employee and line manager at the days before
/// its due date that the setting <c>hrm.lnd.reminder_days</c> lists and on the day (<c>hrm.training.due</c>), and tells HR once when it is overdue (<c>hrm.training.overdue</c>); each stage goes once
/// for an item and one met late gets the nearest stage only. A certification (the latest uncorrected learning record of a course with an expiry date) reminds at the days of
/// <c>hrm.lnd.certification_reminder_days</c> (<c>hrm.certification.expiring</c>), once per stage and per record, so a renewal reminds again; an expired one is only listed. Only current
/// employments are reminded about. The change log names the job actor.
/// </summary>
internal sealed class TrainingDailyJob(IClock clock) : IJobHandler
{
    private static readonly string[] CurrentStatuses = ["active", "on_notice"];

    public string Code => LearningEvents.DailyJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var org = job.Services.GetRequiredService<IOrgStructure>();
        List<Guid> companies;
        var (reader, _) = context.OpenReader();
        await using (reader.ConfigureAwait(false))
        {
            var ruled = await reader.Set<MandatoryTrainingRule>().AsNoTracking().Where(r => r.Status == TrainingStatus.RuleActive).Select(r => r.CompanyId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
            var certified = await reader.Set<LearningRecord>().AsNoTracking().Where(r => r.ExpiresOn != null).Select(r => r.CompanyId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
            var bonded = await reader.Set<Domain.Generated.TrainingBond>().AsNoTracking().Where(b => b.Status == BondRules.Active).Select(b => b.CompanyId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
            companies = [.. ruled.Union(certified).Union(bonded).OrderBy(c => c)];
        }

        var (made, closed, reminded, overdue, certs) = (0, 0, 0, 0, 0);
        foreach (var companyId in companies)
        {
            var (m, c, r, o, x) = (0, 0, 0, 0, 0);
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                (m, c, r, o, x) = (0, 0, 0, 0, 0);
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var today = await context.TodayAsync(applier, companyId, ct).ConfigureAwait(false);
                var refresh = await new TrainingEngine(db, org).RefreshAsync(companyId, today, context.Now, context.Actor, null, ct).ConfigureAwait(false);
                (m, c) = (refresh.Created + refresh.NextRounds, refresh.Completed);
                (r, o) = await RemindRequirementsAsync(context, db, applier, companyId, today, ct).ConfigureAwait(false);
                x = await RemindCertificationsAsync(context, db, applier, companyId, today, ct).ConfigureAwait(false);

                // S1.50b item 7 (LND-06): a bond whose obligation has ended (and that no waiver waits on) is fulfilled; nothing is ever recovered for it.
                foreach (var bond in await db.Set<Domain.Generated.TrainingBond>().Where(b => b.CompanyId == companyId && b.Status == BondRules.Active && b.ObligationUntil < today && b.WaiverInstanceId == null).ToListAsync(ct).ConfigureAwait(false))
                {
                    bond.Status = BondRules.Fulfilled;
                    EmploymentApplier.Bump(bond, context.Now, context.Actor);
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            (made, closed, reminded, overdue, certs) = (made + m, closed + c, reminded + r, overdue + o, certs + x);
        }

        await job.LogAsync("info", $"{made} required-training items made, {closed} met, {reminded} reminders and {overdue} overdue notices raised, {certs} certification reminders raised.", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(int Reminders, int Overdue)> RemindRequirementsAsync(DocumentJobContext context, Infrastructure.Generated.HrmDbContext db, EmploymentApplier applier, Guid companyId, DateOnly today, CancellationToken ct)
    {
        var leads = TrainingRules.Leads(await context.ListSettingAsync(HrmSettingKeys.HrmLndReminderDays, companyId, ct).ConfigureAwait(false));
        var open = await db.Set<TrainingRequirement>().Where(r => r.CompanyId == companyId && (r.Status == TrainingStatus.Due || r.Status == TrainingStatus.Overdue)).OrderBy(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => open.Select(r => r.EmploymentId).Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
        var ruleIds = open.Select(r => r.RuleId).Distinct().ToList();
        var rules = await db.Set<MandatoryTrainingRule>().AsNoTracking().Where(r => ruleIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct).ConfigureAwait(false);
        var courseIds = rules.Values.Select(r => r.CourseId).Distinct().ToList();
        var courses = await db.Set<Course>().AsNoTracking().Where(c => courseIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct).ConfigureAwait(false);
        var (reminders, overdue) = (0, 0);
        foreach (var req in open)
        {
            if (!employments.TryGetValue(req.EmploymentId, out var employment) || !CurrentStatuses.Contains(employment.Status))
            {
                continue;
            }

            var stage = TrainingRules.StageOn(req.DueDate, today, leads);
            if (!TrainingRules.IsNewStage(stage, req.ReminderStage, leads))
            {
                continue;
            }

            var course = courses.GetValueOrDefault(rules[req.RuleId].CourseId);
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["requirement_id"] = req.Id,
                ["employment_id"] = employment.Id,
                ["company_id"] = companyId,
                ["employee_no"] = employment.EmployeeNo,
                ["course_name"] = course is null ? string.Empty : CourseName(course),
                ["due_date"] = req.DueDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            };
            if (stage == "overdue")
            {
                payload["link"] = $"/learning/compliance?employment={employment.Id}";
                applier.RaiseFor(LearningEvents.TrainingOverdue, LearningEvents.RequirementAggregateType, req.Id, context.Now, context.Actor, payload);
                overdue++;
            }
            else
            {
                payload["employee_user_id"] = employment.UserRef;
                payload["manager_user_id"] = await DocumentJobContext.ManagerUserAsync(db, employment.Id, today, ct).ConfigureAwait(false);
                payload["link"] = "/learning/my";
                applier.RaiseFor(LearningEvents.TrainingDue, LearningEvents.RequirementAggregateType, req.Id, context.Now, context.Actor, payload);
                reminders++;
            }

            req.ReminderStage = stage;
            req.RemindedOn = today;
            EmploymentApplier.Bump(req, context.Now, context.Actor);
        }

        return (reminders, overdue);
    }

    private static async Task<int> RemindCertificationsAsync(DocumentJobContext context, Infrastructure.Generated.HrmDbContext db, EmploymentApplier applier, Guid companyId, DateOnly today, CancellationToken ct)
    {
        var leads = TrainingRules.Leads(await context.ListSettingAsync(HrmSettingKeys.HrmLndCertificationReminderDays, companyId, ct).ConfigureAwait(false));
        if (leads.Count == 0)
        {
            return 0;
        }

        var horizon = today.AddDays(leads.Max());
        var all = await db.Set<LearningRecord>().AsNoTracking()
            .Where(r => r.CompanyId == companyId && !db.Set<LearningRecord>().Any(n => n.CorrectsRecordId == r.Id)
                && db.Set<LearningRecord>().Any(x => x.EmploymentId == r.EmploymentId && x.CourseId == r.CourseId && x.ExpiresOn != null && x.ExpiresOn <= horizon))
            .ToListAsync(ct).ConfigureAwait(false);
        var latest = all.GroupBy(r => (r.EmploymentId, Course: r.CourseId ?? r.Id)).Select(g => g.OrderByDescending(r => r.CompletedOn).ThenByDescending(r => r.Id).First()).Where(r => r.ExpiresOn != null && r.ExpiresOn <= horizon).ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => latest.Select(r => r.EmploymentId).Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
        var recordIds = latest.Select(r => r.Id).ToList();
        var sent = (await db.Set<CertificationReminder>().AsNoTracking().Where(s => recordIds.Contains(s.LearningRecordId)).Select(s => new { s.LearningRecordId, s.Stage }).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(s => s.LearningRecordId).ToDictionary(g => g.Key, g => g.Select(s => s.Stage).ToList());
        var count = 0;
        foreach (var record in latest.OrderBy(r => r.Id))
        {
            if (!employments.TryGetValue(record.EmploymentId, out var employment) || !CurrentStatuses.Contains(employment.Status))
            {
                continue;
            }

            var expires = record.ExpiresOn!.Value;
            var stage = TrainingRules.CertificationStageOn(expires, today, leads);
            if (stage is null or "expired" || !TrainingRules.IsNewCertificationStage(stage, sent.GetValueOrDefault(record.Id) ?? [], leads))
            {
                continue;
            }

            applier.RaiseFor(LearningEvents.CertificationExpiring, LearningEvents.CertificationAggregateType, record.Id, context.Now, context.Actor, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["record_id"] = record.Id,
                ["employment_id"] = employment.Id,
                ["company_id"] = companyId,
                ["employee_no"] = employment.EmployeeNo,
                ["course_name"] = record.Title,
                ["expiry_date"] = expires.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                ["employee_user_id"] = employment.UserRef,
                ["manager_user_id"] = await DocumentJobContext.ManagerUserAsync(db, employment.Id, today, ct).ConfigureAwait(false),
                ["link"] = "/learning/my",
            });
            db.Add(new CertificationReminder
            {
                Id = Guid.CreateVersion7(context.Now),
                CompanyId = companyId,
                LearningRecordId = record.Id,
                ExpiryDate = expires,
                Stage = stage,
                SentOn = today,
                CreatedAt = context.Now,
                CreatedBy = context.Actor,
            });
            count++;
        }

        return count;
    }

    private static string CourseName(Course course)
    {
        var names = course.NameI18n.RootElement;
        return names.TryGetProperty("en", out var en) && en.GetString() is { Length: > 0 } text ? text : course.Code;
    }
}
