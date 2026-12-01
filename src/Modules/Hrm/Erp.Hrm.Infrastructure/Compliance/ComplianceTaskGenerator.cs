using System.Text.Json;
using Erp.Hrm.Application.Compliance;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>
/// Makes the tasks of an obligation (slice S1.46a Build item 1; FR-HRM-CPL-01): one task per period whose due date lies between today and <c>hrm.cpl.ahead_days</c> ahead (and, when the customer set a
/// start date in the past, the periods since then, at most 36 months back). A period that already has a task is left alone. Used by the service (on create, change and "generate now") and by the daily job.
/// The caller saves; a unique key (obligation, period) makes a second writer fail instead of duplicating.
/// </summary>
internal static class ComplianceTaskGenerator
{
    private const int MonthsBack = 36;

    public static async Task<int> GenerateAsync(HrmDbContext db, ComplianceObligation obligation, DateOnly today, int aheadDays, DateTimeOffset now, Guid actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(obligation);
        if (!obligation.IsActive || ComplianceRules.ParseRecurrence(obligation.Recurrence.RootElement).Value is not { } recurrence)
        {
            return 0;
        }

        var leads = ComplianceRules.ParseLeads(obligation.LeadDays?.RootElement).Value ?? [];
        var from = obligation.StartsOn is { } start && start < today ? (start > today.AddMonths(-MonthsBack) ? start : today.AddMonths(-MonthsBack)) : today;
        var periods = ComplianceRules.Periods(recurrence, from, today.AddDays(aheadDays), obligation.StartsOn, obligation.EndsOn);
        if (periods.Count == 0)
        {
            return 0;
        }

        var labels = periods.Select(p => p.Label).ToList();
        var have = (await db.Set<ComplianceTask>().AsNoTracking().Where(t => t.ObligationId == obligation.Id && labels.Contains(t.PeriodLabel)).Select(t => t.PeriodLabel).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var made = 0;
        foreach (var period in periods.Where(p => !have.Contains(p.Label)))
        {
            db.Add(new ComplianceTask
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = obligation.CompanyId,
                ObligationId = obligation.Id,
                PeriodLabel = period.Label,
                PeriodStart = period.Start,
                PeriodEnd = period.End,
                DueDate = period.Due,
                Status = ComplianceRules.StatusOn(period.Due, today, leads),
                CreatedAt = now,
                CreatedBy = actor,
                UpdatedAt = now,
                UpdatedBy = actor,
                RowVersion = 1,
            });
            made++;
        }

        return made;
    }

    /// <summary>The lead days of an obligation, largest first.</summary>
    public static IReadOnlyList<int> LeadsOf(ComplianceObligation obligation) => ComplianceRules.ParseLeads(obligation.LeadDays?.RootElement).Value ?? [];

    public static JsonDocument Doc(object value) => JsonSerializer.SerializeToDocument(value);
}
