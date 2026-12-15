using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Checklists;

/// <summary>
/// Whether the record an item's action asks for exists (slice S1.73b; FR-HRM-ONB-02, ONB-10, R-1275 to R-1278). The answer reads the real records of the employment, never a flag the person sets:
/// a document handed in (waiting or verified) of the named type, an acknowledgement of a publication of the named policy, a current bank account, a submitted or locked response of a form made
/// for this very item (context <c>onboarding</c>, the item's id) of the named form. A check-in is held between people and is never checked.
/// </summary>
internal static class ChecklistActions
{
    public const string ContextOnboarding = "onboarding";
    private static readonly string[] HandedIn = ["submitted", "verified"];
    private static readonly string[] Answered = ["submitted", "locked"];

    public static async Task<bool> IsDoneAsync(HrmDbContext db, Guid employmentId, Guid itemId, string? kind, string? reference, DateOnly today, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (kind is null || !ChecklistActionKinds.Checkable.Contains(kind))
        {
            return true;
        }

        switch (kind)
        {
            case ChecklistActionKinds.Document:
                return await db.Set<EmployeeDocument>().AsNoTracking().AnyAsync(d => d.EmploymentId == employmentId && d.DocumentType == reference && HandedIn.Contains(d.Status), ct).ConfigureAwait(false);
            case ChecklistActionKinds.Policy:
                return await (from a in db.Set<PolicyAcknowledgement>().AsNoTracking()
                              join p in db.Set<PolicyPublication>().AsNoTracking() on a.PublicationId equals p.Id
                              where a.EmploymentId == employmentId && p.PolicyCode == reference
                              select a.Id).AnyAsync(ct).ConfigureAwait(false);
            case ChecklistActionKinds.BankDetails:
                return await db.Set<EmployeeBankAccount>().AsNoTracking().AnyAsync(b => b.EmploymentId == employmentId && (b.ValidTo == null || b.ValidTo >= today), ct).ConfigureAwait(false);
            default: // form, survey
                return await (from r in db.Set<FormResponse>().AsNoTracking()
                              join v in db.Set<FormVersion>().AsNoTracking() on r.FormVersionId equals v.Id
                              join f in db.Set<FormDefinition>().AsNoTracking() on v.FormId equals f.Id
                              where r.SubjectEmploymentId == employmentId && r.ContextType == ContextOnboarding && r.ContextId == itemId && f.Code == reference && Answered.Contains(r.Status)
                              select r.Id).AnyAsync(ct).ConfigureAwait(false);
        }
    }
}
