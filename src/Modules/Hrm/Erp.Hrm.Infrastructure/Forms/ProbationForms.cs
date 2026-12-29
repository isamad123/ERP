using Erp.Hrm.Application.Forms;
using Erp.Hrm.Application.Policies;
using Erp.Hrm.Application.Separations;
using Erp.Hrm.Contracts.Forms;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Contracts.Separations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Checklists;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Forms;

/// <summary>
/// The form of a probation review (G30; FR-HRM-ONB-12, FR-HRM-PRF-03): which form the policy names, the response that belongs to a review (<c>hrm.probation_records.review_form_response_id</c>) and
/// its states. The manager signs it with the proposal (<c>submitted</c>), HR with the approval (<c>locked</c>); a proposal refused, withdrawn or sent back makes it a <c>draft</c> again. HR answers the
/// sections that are HR's alone while the proposal waits.
/// </summary>
internal static class ProbationForms
{
    public static readonly string[] OpenStatuses = ["in_progress", "extended"];

    /// <summary>What the manager signs, and what gives the score: HR's own section never does, because the manager may see the score.</summary>
    public static readonly string[] Signs = [FormRoles.Manager];

    private static readonly string[] HrOnly = [FormRoles.Hr];

    /// <summary>The proposal lies with HR. One that HR sent back keeps its outcome and has no time of proposal until it is made again.</summary>
    public static bool Waits(ProbationRecord p) => Proposed(p) && p.WorkflowInstanceId is not null && p.ProposedAt is not null;

    public static bool SentBack(ProbationRecord p) => Proposed(p) && p.WorkflowInstanceId is not null && p.ProposedAt is null;

    /// <summary>
    /// A proposal about the review that is open now. An extension that HR approved leaves its proposal on the record with the very day the probation was extended to; it is done, and the next review
    /// begins without one (a new extension is always to a later day).
    /// </summary>
    public static bool Proposed(ProbationRecord p) => OpenStatuses.Contains(p.Status) && p.ProposedOutcome is not null && (p.ProposedExtensionTo is null || p.ProposedExtensionTo != p.ExtendedTo);

    /// <summary>The code of the form the probation policy in force on this day names for the person, or null.</summary>
    public static async Task<string?> CodeAsync(IPolicyResolver policies, Guid employmentId, DateOnly today, CancellationToken ct) =>
        ProbationPolicy.ReviewForm(SeparationRules.FirstMatch(await policies.ResolveAsync(employmentId, ProbationPolicy.Type, today, ct).ConfigureAwait(false)));

    /// <summary>The published version of a form of this company, or null when there is none in use.</summary>
    public static async Task<(FormDefinition Form, Guid Version)?> PublishedAsync(HrmDbContext db, Guid companyId, string code, CancellationToken ct)
    {
        var form = await db.Set<FormDefinition>().AsNoTracking()
            .FirstOrDefaultAsync(f => f.CompanyId == companyId && f.Code == code && f.Purpose == FormPurposes.ProbationReview && f.IsActive && !f.IsDeleted && f.ActiveVersionId != null, ct).ConfigureAwait(false);
        return form is null ? null : (form, form.ActiveVersionId!.Value);
    }

    /// <summary>The probation whose present review this response is the form of, or null.</summary>
    public static async Task<ProbationRecord?> ReviewOfAsync(HrmDbContext db, FormResponse row, CancellationToken ct) => row.ContextType != FormValues.ContextProbation ? null
        : await db.Set<ProbationRecord>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == row.ContextId && p.ReviewFormResponseId == row.Id, ct).ConfigureAwait(false);

    /// <summary>
    /// The probations of <paramref name="ids"/> whose result the person may not know yet: "not confirmed" while the exit it started is not accepted (R-1748). Their signed forms are not shown to them.
    /// </summary>
    public static async Task<HashSet<Guid>> UntoldAsync(HrmDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var ended = await db.Set<ProbationRecord>().AsNoTracking().Where(p => ids.Contains(p.Id) && p.Status == "not_confirmed").Select(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        if (ended.Count == 0)
        {
            return [];
        }

        var exits = await db.Set<Separation>().AsNoTracking().Where(s => s.SourceProbationId != null && ended.Contains(s.SourceProbationId.Value))
            .Select(s => new { Probation = s.SourceProbationId!.Value, s.Status }).ToListAsync(ct).ConfigureAwait(false);
        return [.. ended.Except(exits.Where(s => MyExitRules.Shown(sentByPerson: false, s.Status)).Select(s => s.Probation))];
    }

    public static bool ManagerPartComplete(FormSchemaDocument schema, FormResponse row) => FormRules.IsComplete(schema, Signs, row.Answers.RootElement);

    public static bool HrPartOpen(FormSchemaDocument schema, FormResponse row) => !FormRules.IsComplete(FormRules.HrPart(schema), HrOnly, row.Answers.RootElement);

    /// <summary>How far the forms of some reviews are. <paramref name="codes"/>: what the policy names today, by employment.</summary>
    public static async Task<Dictionary<Guid, ProbationFormView>> ViewsAsync(HrmDbContext db, IReadOnlyCollection<ProbationRecord> rows, IReadOnlyDictionary<Guid, string?> codes, CancellationToken ct)
    {
        var ids = rows.Select(r => r.ReviewFormResponseId).OfType<Guid>().ToList();
        var responses = await db.Set<FormResponse>().AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct).ConfigureAwait(false);
        var versionIds = responses.Values.Select(r => r.FormVersionId).Distinct().ToList();
        var versions = await db.Set<FormVersion>().AsNoTracking().Where(v => versionIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct).ConfigureAwait(false);
        var formIds = versions.Values.Select(v => v.FormId).Distinct().ToList();
        var companies = rows.Select(r => r.CompanyId).Distinct().ToList();
        var named = codes.Values.OfType<string>().Distinct().ToList();
        var forms = await db.Set<FormDefinition>().AsNoTracking().Where(f => formIds.Contains(f.Id) || (companies.Contains(f.CompanyId) && named.Contains(f.Code))).ToListAsync(ct).ConfigureAwait(false);
        var views = new Dictionary<Guid, ProbationFormView>();
        foreach (var row in rows)
        {
            var code = codes.GetValueOrDefault(row.EmploymentId);
            var response = row.ReviewFormResponseId is { } id ? responses.GetValueOrDefault(id) : null;
            if (response is { Status: "locked" } && OpenStatuses.Contains(row.Status))
            {
                response = null; // the signed form of the review before the extension; this one has none yet
            }

            // A draft that the policy no longer asks for is no part of the review.
            if (response is { Status: "draft" } && code is null || response is null && (code is null || !OpenStatuses.Contains(row.Status)))
            {
                continue;
            }

            if (response is null)
            {
                views[row.Id] = new ProbationFormView(true, NameOf(forms.Find(f => f.CompanyId == row.CompanyId && f.Code == code && !f.IsDeleted)), null, ProbationFormStatuses.NotStarted, false, false, null);
                continue;
            }

            var version = versions[response.FormVersionId];
            var (schema, _) = FormRules.ParseSchema(version.Schema.RootElement);
            views[row.Id] = new ProbationFormView(code is not null, NameOf(forms.Find(f => f.Id == version.FormId)), response.Id, response.Status switch { "draft" => ProbationFormStatuses.Draft, "locked" => ProbationFormStatuses.SignedOff, _ => ProbationFormStatuses.Sent },
                response.Status != "draft" || (schema is not null && ManagerPartComplete(schema, response)), response.Status != "locked" && schema is not null && HrPartOpen(schema, response), response.SubmittedAt);
        }

        return views;
    }

    private static Dictionary<string, string> NameOf(FormDefinition? form) =>
        form is null ? new Dictionary<string, string>(StringComparer.Ordinal) : ChecklistTemplateService.TextFrom(form.NameI18n);
}
