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
/// its states. The manager signs it with the proposal (<c>submitted</c>), HR with the approval (<c>locked</c>); a proposal refused, withdrawn or sent back makes it a <c>draft</c> again. The manager's part
/// is written and signed by one person (<see cref="WrittenByAsync"/>, R-3703); everybody else of HR answers only the sections that are HR's alone, in the draft and while the proposal waits. An approved
/// extension lets go of the form: the record names only the form of the review that is open now.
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
    /// A proposal about the review that is open now. The approval of an extension clears its proposal; records extended before that rule (R-3701) still hold it. An extension is always proposed to a day
    /// after the last one, so a proposal to a day the probation already reaches is done.
    /// </summary>
    public static bool Proposed(ProbationRecord p) => OpenStatuses.Contains(p.Status) && p.ProposedOutcome is not null && (p.ProposedExtensionTo is null || p.ProposedExtensionTo > (p.ExtendedTo ?? p.EndDate));

    /// <summary>What was proposed goes, with its request: the review it was about is over, or a new proposal may be made.</summary>
    public static void ClearProposal(ProbationRecord p)
    {
        p.ProposedOutcome = null;
        p.ProposedExtensionTo = null;
        p.ProposalComments = null;
        p.ProposedBy = null;
        p.ProposedAt = null;
        p.WorkflowInstanceId = null;
    }

    /// <summary>
    /// Whether this person writes the manager's part of the form and signs it with the proposal: the respondent, or whoever of HR began it (nobody named). Nobody else changes that part, so nobody signs
    /// what another person wrote (R-3703).
    /// </summary>
    public static async Task<bool> WrittenByAsync(HrmDbContext db, FormResponse form, Guid user, CancellationToken ct) => form.RespondentEmploymentId is { } writer
        ? await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == writer && e.UserRef == user, ct).ConfigureAwait(false)
        : form.CreatedBy == user;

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
    /// The signed forms among the <paramref name="responses"/> whose result the person may not know yet: "not confirmed" while the exit it started is not accepted (R-1748). Only the form of that very
    /// review: one the person could read before (the review that ended with an extension) stays, because its going would tell them (R-3704).
    /// </summary>
    public static async Task<HashSet<Guid>> UntoldAsync(HrmDbContext db, IReadOnlyCollection<Guid> responses, CancellationToken ct)
    {
        var reviews = await db.Set<ProbationRecord>().AsNoTracking().Where(p => p.Status == "not_confirmed" && p.ReviewFormResponseId != null && responses.Contains(p.ReviewFormResponseId.Value))
            .Select(p => new { p.Id, Response = p.ReviewFormResponseId!.Value }).ToListAsync(ct).ConfigureAwait(false);
        var ended = reviews.Select(r => r.Id).ToList();
        if (ended.Count == 0)
        {
            return [];
        }

        var exits = await db.Set<Separation>().AsNoTracking().Where(s => s.SourceProbationId != null && ended.Contains(s.SourceProbationId.Value))
            .Select(s => new { Probation = s.SourceProbationId!.Value, s.Status }).ToListAsync(ct).ConfigureAwait(false);
        var told = exits.Where(s => MyExitRules.Shown(sentByPerson: false, s.Status)).Select(s => s.Probation).ToHashSet();
        return [.. reviews.Where(r => !told.Contains(r.Id)).Select(r => r.Response)];
    }

    public static bool ManagerPartComplete(FormSchemaDocument schema, FormResponse row) => FormRules.IsComplete(schema, Signs, row.Answers.RootElement);

    public static bool HrPartOpen(FormSchemaDocument schema, FormResponse row) => !FormRules.IsComplete(FormRules.HrPart(schema), HrOnly, row.Answers.RootElement);

    /// <summary>How far the forms of some reviews are, for the person <paramref name="user"/>. <paramref name="codes"/>: what the policy names today, by employment.</summary>
    public static async Task<Dictionary<Guid, ProbationFormView>> ViewsAsync(HrmDbContext db, IReadOnlyCollection<ProbationRecord> rows, IReadOnlyDictionary<Guid, string?> codes, Guid user, CancellationToken ct)
    {
        var ids = rows.Select(r => r.ReviewFormResponseId).OfType<Guid>().ToList();
        var responses = await db.Set<FormResponse>().AsNoTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct).ConfigureAwait(false);
        var versionIds = responses.Values.Select(r => r.FormVersionId).Distinct().ToList();
        var versions = await db.Set<FormVersion>().AsNoTracking().Where(v => versionIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct).ConfigureAwait(false);
        var formIds = versions.Values.Select(v => v.FormId).Distinct().ToList();
        var companies = rows.Select(r => r.CompanyId).Distinct().ToList();
        var named = codes.Values.OfType<string>().Distinct().ToList();
        var forms = await db.Set<FormDefinition>().AsNoTracking().Where(f => formIds.Contains(f.Id) || (companies.Contains(f.CompanyId) && named.Contains(f.Code))).ToListAsync(ct).ConfigureAwait(false);
        var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user).Select(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
        var views = new Dictionary<Guid, ProbationFormView>();
        foreach (var row in rows)
        {
            var code = codes.GetValueOrDefault(row.EmploymentId);
            var response = row.ReviewFormResponseId is { } id ? responses.GetValueOrDefault(id) : null;

            // A draft that the policy no longer asks for, or of a probation that ended without it, is no part of the review.
            if (response is { Status: "draft" } && (code is null || !OpenStatuses.Contains(row.Status)) || response is null && (code is null || !OpenStatuses.Contains(row.Status)))
            {
                continue;
            }

            if (response is null)
            {
                views[row.Id] = new ProbationFormView(true, NameOf(forms.Find(f => f.CompanyId == row.CompanyId && f.Code == code && !f.IsDeleted)), null, ProbationFormStatuses.NotStarted, false, false, null, false, null);
                continue;
            }

            var version = versions[response.FormVersionId];
            var (schema, _) = FormRules.ParseSchema(version.Schema.RootElement);
            views[row.Id] = new ProbationFormView(code is not null, NameOf(forms.Find(f => f.Id == version.FormId)), response.Id, response.Status switch { "draft" => ProbationFormStatuses.Draft, "locked" => ProbationFormStatuses.SignedOff, _ => ProbationFormStatuses.Sent },
                response.Status != "draft" || (schema is not null && ManagerPartComplete(schema, response)), response.Status != "locked" && schema is not null && HrPartOpen(schema, response), response.SubmittedAt,
                response.RespondentEmploymentId is { } writer ? own.Contains(writer) : response.CreatedBy == user, response.RowVersion);
        }

        return views;
    }

    private static Dictionary<string, string> NameOf(FormDefinition? form) =>
        form is null ? new Dictionary<string, string>(StringComparer.Ordinal) : ChecklistTemplateService.TextFrom(form.NameI18n);
}
