using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;

namespace Erp.Hrm.Infrastructure.Separations;

/// <summary>
/// Records an employment event the HR module itself decided (a confirmation signed off, a separation whose last working day is over) and puts it into force in the caller's transaction, the way
/// the employment change service does for an event that needs no approval: the event row, the assignment rows, the employment fields and <c>hrm.employee_changed</c> (or
/// <c>hrm.employee_separated</c>), then a save. The approval that justified it (HR's sign-off, the accepted separation) is recorded by the caller. Returns a localization key when the timeline refuses it.
/// </summary>
internal static class EmploymentEventWriter
{
    public static async Task<(EmploymentEvent? Event, string? Refused)> RecordAsync(
        HrmDbContext db, EmploymentApplier applier, Employment employment, string kind, string reasonCode, DateOnly effectiveDate, string? notes, DateOnly today, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(applier);
        ArgumentNullException.ThrowIfNull(employment);
        var events = await applier.EventsAsync(employment.Id, ct).ConfigureAwait(false);
        var e = new EmploymentEvent
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = employment.CompanyId,
            EmploymentId = employment.Id,
            Kind = kind,
            ReasonCode = reasonCode,
            EffectiveDate = effectiveDate,
            Notes = notes,
            Status = "draft",
            CreatedAt = now,
            CreatedBy = actor,
            UpdatedAt = now,
            UpdatedBy = actor,
            RowVersion = 1,
        };
        EmploymentApplier.SetApplied(e, events, today, now, actor);
        db.Add(e);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        List<EmploymentEvent> all = [.. events, e];
        if (await applier.SyncRowsAsync(employment, all, now, actor, ct).ConfigureAwait(false) is { } refused)
        {
            return (null, refused);
        }

        await applier.ApplyEmploymentFieldsAsync(employment, e, today, ct).ConfigureAwait(false);
        if (EmploymentApplier.Announces(e, all, today))
        {
            applier.RaiseChanged(employment, e, all, now, actor);
        }

        EmploymentApplier.Bump(employment, now, actor);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (e, null);
    }
}
