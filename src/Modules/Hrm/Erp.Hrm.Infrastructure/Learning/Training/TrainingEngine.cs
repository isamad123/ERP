using Erp.Hrm.Application.Learning;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Contracts.Learning;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Learning.Training;

/// <summary>What one refresh of a company's required training did.</summary>
internal sealed record TrainingRefresh(int Created, int Completed, int NextRounds, int Overdue)
{
    public static TrainingRefresh None { get; } = new(0, 0, 0, 0);

    public TrainingRefresh Plus(TrainingRefresh other) => new(Created + other.Created, Completed + other.Completed, NextRounds + other.NextRounds, Overdue + other.Overdue);
}

/// <summary>
/// Works out the required-training items of a company (slice S1.50b Build item 5; FR-HRM-LND-04), in the caller's transaction: (1) every active, started rule
/// makes an item for each current employee its S1.23 rule matches and who has none of that rule yet (a new joiner counts from the joining date, a person already
/// employed from the rule's start); (2) an open item is met by the person's latest uncorrected learning record of the course (passed or completed, dated on
/// or after the item's anchor); (3) a met item of a repeating rule starts the next round (the completion plus the repeat months, or the expiry date of the
/// certification the course awarded); (4) an open item is due until its due date has passed, then overdue. The service (on a rule saved) and the daily job call it.
/// It never deletes: a rule changed to match fewer people leaves the items already made.
/// </summary>
internal sealed class TrainingEngine(HrmDbContext db, IOrgStructure org)
{
    /// <summary>Who works here: required training is made for them, and the report counts them.</summary>
    internal static readonly string[] CurrentStatuses = ["active", "on_notice"];
    private static readonly string[] DoneOutcomes = ["passed", "completed"];

    public async Task<TrainingRefresh> RefreshAsync(Guid companyId, DateOnly today, DateTimeOffset now, Guid actor, Guid? onlyRule, CancellationToken ct)
    {
        // One refresh of a company at a time (the daily job, a rule saved and "apply now" can overlap): the lock is held to the end of the caller's transaction, and the
        // second caller then reads what the first one made, so no item is made twice.
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.training_refresh:" + companyId.ToString("D")}, 0))", ct).ConfigureAwait(false);
        var rules = await db.Set<MandatoryTrainingRule>().Where(r => r.CompanyId == companyId && r.Status == TrainingStatus.RuleActive && (onlyRule == null || r.Id == onlyRule)).ToListAsync(ct).ConfigureAwait(false);
        if (rules.Count == 0)
        {
            return TrainingRefresh.None;
        }

        var created = await MakeAsync(companyId, rules, today, now, actor, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var completed = await CompleteAsync(rules, now, actor, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var next = await NextRoundsAsync(rules, today, now, actor, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var overdue = await MarkStatusAsync(rules, today, now, actor, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new TrainingRefresh(created, completed, next, overdue);
    }

    private async Task<int> MakeAsync(Guid companyId, List<MandatoryTrainingRule> rules, DateOnly today, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var everyone = await PolicyAttributeReader.CompanyAsync(db, companyId, CurrentStatuses, today, ct).ConfigureAwait(false);
        var made = 0;
        foreach (var rule in rules)
        {
            var start = rule.StartsOn ?? DateOnly.FromDateTime(rule.CreatedAt.UtcDateTime);
            if (start > today)
            {
                continue;
            }

            var (parsed, _) = PolicyRules.Parse(rule.AppliesRule.RootElement, PolicyRules.Attributes);
            if (parsed is null)
            {
                continue;
            }

            var roots = PolicyRules.SubtreeRoots(parsed).Distinct().ToList();
            var subtrees = roots.Count == 0 ? new Dictionary<Guid, IReadOnlySet<Guid>>() : await org.SubtreesAsync(roots, today, ct).ConfigureAwait(false);
            var has = (await db.Set<TrainingRequirement>().AsNoTracking().Where(r => r.RuleId == rule.Id).Select(r => r.EmploymentId).Distinct().ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
            foreach (var (employment, attributes) in everyone.OrderBy(x => x.Employment.EmployeeNo, StringComparer.Ordinal))
            {
                if (has.Contains(employment.Id) || !PolicyRules.Evaluate(parsed, attributes, subtrees).Met)
                {
                    continue;
                }

                var anchor = TrainingRules.Anchor(employment.JoiningDate, start);
                var due = TrainingRules.DueDate(anchor, rule.DueWithinDays);
                db.Add(NewRequirement(rule, employment.Id, 1, anchor, due, today, now, actor));
                made++;
            }
        }

        return made;
    }

    private static TrainingRequirement NewRequirement(MandatoryTrainingRule rule, Guid employmentId, int round, DateOnly anchor, DateOnly due, DateOnly today, DateTimeOffset now, Guid actor) => new()
    {
        Id = Guid.CreateVersion7(now),
        CompanyId = rule.CompanyId,
        RuleId = rule.Id,
        EmploymentId = employmentId,
        RoundNo = round,
        DueDate = due,
        AnchorDate = anchor,
        Status = TrainingRules.OpenStatus(due, today),
        CreatedAt = now,
        CreatedBy = actor,
        UpdatedAt = now,
        UpdatedBy = actor,
        RowVersion = 1,
    };

    /// <summary>The latest uncorrected record of each (person, course) that passed or completed the course.</summary>
    private async Task<Dictionary<(Guid Employment, Guid Course), List<LearningRecord>>> DoneRecordsAsync(IReadOnlyCollection<Guid> employments, IReadOnlyCollection<Guid> courses, CancellationToken ct)
    {
        var rows = await db.Set<LearningRecord>().AsNoTracking()
            .Where(r => employments.Contains(r.EmploymentId) && r.CourseId != null && courses.Contains(r.CourseId.Value)
                && (r.Outcome == null || DoneOutcomes.Contains(r.Outcome))
                && !db.Set<LearningRecord>().Any(n => n.CorrectsRecordId == r.Id))
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.GroupBy(r => (r.EmploymentId, r.CourseId!.Value)).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.CompletedOn).ThenBy(r => r.Id).ToList());
    }

    private async Task<int> CompleteAsync(List<MandatoryTrainingRule> rules, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var ruleIds = rules.Select(r => r.Id).ToList();
        var open = await db.Set<TrainingRequirement>().Where(r => ruleIds.Contains(r.RuleId) && (r.Status == TrainingStatus.Due || r.Status == TrainingStatus.Overdue)).ToListAsync(ct).ConfigureAwait(false);
        if (open.Count == 0)
        {
            return 0;
        }

        var byRule = rules.ToDictionary(r => r.Id);
        var done = await DoneRecordsAsync(open.Select(r => r.EmploymentId).Distinct().ToList(), rules.Select(r => r.CourseId).Distinct().ToList(), ct).ConfigureAwait(false);
        // A record meets one round only: the round that follows a completion starts on the completion's own date, so the same record must not meet it too.
        var employmentIds = open.Select(r => r.EmploymentId).Distinct().ToList();
        var used = (await db.Set<TrainingRequirement>().AsNoTracking().Where(r => ruleIds.Contains(r.RuleId) && employmentIds.Contains(r.EmploymentId) && r.LearningRecordId != null)
            .Select(r => r.LearningRecordId!.Value).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var count = 0;
        foreach (var req in open)
        {
            var rule = byRule[req.RuleId];
            var anchor = req.AnchorDate ?? DateOnly.MinValue;
            if (done.TryGetValue((req.EmploymentId, rule.CourseId), out var records) && records.FirstOrDefault(r => r.CompletedOn >= anchor && !used.Contains(r.Id)) is { } record)
            {
                req.Status = TrainingStatus.Completed;
                req.LearningRecordId = record.Id;
                req.CompletedOn = record.CompletedOn;
                used.Add(record.Id);
                EmploymentApplier.Bump(req, now, actor);
                count++;
            }
        }

        return count;
    }

    private async Task<int> NextRoundsAsync(List<MandatoryTrainingRule> rules, DateOnly today, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var made = 0;
        foreach (var rule in rules)
        {
            var all = await db.Set<TrainingRequirement>().AsNoTracking().Where(r => r.RuleId == rule.Id).ToListAsync(ct).ConfigureAwait(false);
            var latest = all.GroupBy(r => r.EmploymentId).Select(g => TrainingRules.NewestFirst(g, r => r.RoundNo).First()).Where(r => r.Status == TrainingStatus.Completed && r.CompletedOn != null).ToList();
            if (latest.Count == 0)
            {
                continue;
            }

            var recordIds = latest.Where(r => r.LearningRecordId != null).Select(r => r.LearningRecordId!.Value).ToList();
            var expiries = await db.Set<LearningRecord>().AsNoTracking().Where(r => recordIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.ExpiresOn, ct).ConfigureAwait(false);
            var current = (await db.Set<Employment>().AsNoTracking().Where(e => latest.Select(l => l.EmploymentId).Contains(e.Id) && CurrentStatuses.Contains(e.Status)).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
            foreach (var last in latest)
            {
                if (!current.Contains(last.EmploymentId))
                {
                    continue;
                }

                var expiry = last.LearningRecordId is { } id && expiries.TryGetValue(id, out var e) ? e : null;
                if (TrainingRules.NextDue(last.CompletedOn!.Value, rule.RecurrenceMonths, expiry) is not { } due)
                {
                    continue;
                }

                db.Add(NewRequirement(rule, last.EmploymentId, (last.RoundNo ?? 0) + 1, last.CompletedOn.Value, due, today, now, actor));
                made++;
            }
        }

        return made;
    }

    private async Task<int> MarkStatusAsync(List<MandatoryTrainingRule> rules, DateOnly today, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var ruleIds = rules.Select(r => r.Id).ToList();
        var open = await db.Set<TrainingRequirement>().Where(r => ruleIds.Contains(r.RuleId) && (r.Status == TrainingStatus.Due || r.Status == TrainingStatus.Overdue)).ToListAsync(ct).ConfigureAwait(false);
        var changed = 0;
        foreach (var req in open)
        {
            var status = TrainingRules.OpenStatus(req.DueDate, today);
            if (status != req.Status)
            {
                req.Status = status;
                EmploymentApplier.Bump(req, now, actor);
                changed++;
            }
        }

        return changed;
    }
}
