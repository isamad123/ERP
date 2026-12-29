using Erp.Hrm.Contracts.Checklists;
using Erp.Hrm.Contracts.Forms;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Checklists;

/// <summary>
/// Whether the record an item's action asks for exists (slice S1.73b; FR-HRM-ONB-02, ONB-10, R-1275 to R-1278). The answer reads the real records of the employment, never a flag the person sets:
/// a document handed in (waiting or verified) of the named type, an acknowledgement of a publication of the named policy, a current bank account or the person's own waiting request for one, a submitted or locked response of a form made
/// for this very item (context <c>onboarding</c>, or <c>exit</c> on an offboarding checklist (S1.71c), the item's id) of the named form. A check-in is held between people and is never checked.
/// </summary>
internal static class ChecklistActions
{
    /// <summary>The form contexts of checklist items: a leaver's form is the confidential exit form (S1.71c, R-1742).</summary>
    public static readonly string[] ItemContexts = [FormValues.ContextOnboarding, FormValues.ContextExit];

    private static readonly string[] HandedIn = ["submitted", "verified"];
    private static readonly string[] Answered = ["submitted", "locked"];

    /// <summary>The context of a form started from an item of a checklist of this kind.</summary>
    public static string ContextOf(string checklistKind) => checklistKind == ChecklistStatuses.Offboarding ? FormValues.ContextExit : FormValues.ContextOnboarding;

    /// <summary>
    /// The owner's own responses to form items of a checklist of this kind (review S1.71c M1, R-1753): the person the checklist is about answers for themself. A response in another context counts
    /// only when it was already sent (an exit form of the time before the confidential context); a draft of that time is left behind.
    /// </summary>
    public static IQueryable<FormResponse> OwnResponses(HrmDbContext db, Guid employmentId, string checklistKind)
    {
        ArgumentNullException.ThrowIfNull(db);
        var context = ContextOf(checklistKind);
        return db.Set<FormResponse>().AsNoTracking()
            .Where(r => r.SubjectEmploymentId == employmentId && r.RespondentEmploymentId == employmentId && ItemContexts.Contains(r.ContextType) && (r.ContextType == context || Answered.Contains(r.Status)));
    }

    /// <summary>Whether the id is an item of an offboarding checklist: its form is the exit form and no other.</summary>
    public static Task<bool> IsOffboardingItemAsync(HrmDbContext db, Guid itemId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.Set<ChecklistItem>().AsNoTracking().AnyAsync(i => i.Id == itemId && db.Set<Checklist>().Any(c => c.Id == i.ChecklistId && c.Kind == ChecklistStatuses.Offboarding), ct);
    }

    public static async Task<bool> IsDoneAsync(HrmDbContext db, IHeldChanges held, Guid employmentId, Guid itemId, string? kind, string? reference, DateOnly today, CancellationToken ct)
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
                // The person's own request counts once it waits for its second person, as a document counts once it is handed in (G4, R-3625).
                return await db.Set<EmployeeBankAccount>().AsNoTracking().AnyAsync(b => b.EmploymentId == employmentId && (b.ValidTo == null || b.ValidTo >= today), ct).ConfigureAwait(false)
                    || (await db.Set<Employment>().AsNoTracking().Where(e => e.Id == employmentId).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } user
                        && await held.LatestAsync(BankAccountPlanner.OwnKind, employmentId, ct, requestedBy: user).ConfigureAwait(false) is { Status: "pending" });
            default: // form, survey
                var responses = await IsOffboardingItemAsync(db, itemId, ct).ConfigureAwait(false)
                    ? OwnResponses(db, employmentId, ChecklistStatuses.Offboarding)
                    : db.Set<FormResponse>().AsNoTracking().Where(r => r.SubjectEmploymentId == employmentId && r.ContextType == FormValues.ContextOnboarding);
                return await (from r in responses
                              join v in db.Set<FormVersion>().AsNoTracking() on r.FormVersionId equals v.Id
                              join f in db.Set<FormDefinition>().AsNoTracking() on v.FormId equals f.Id
                              where r.ContextId == itemId && f.Code == reference && Answered.Contains(r.Status)
                              select r.Id).AnyAsync(ct).ConfigureAwait(false);
        }
    }
}
