using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Notifications;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>Error keys of recruitment part b (slice S1.66b); the texts are in <c>recruitment.{en,ur}.json</c> of the HR contracts.</summary>
internal static class PipelineErrors
{
    public const string NoPipeline = "errors.hrm.pipeline.none_for_posting";
    public const string StageUnknown = "errors.hrm.pipeline.stage_unknown";
    public const string SameStage = "errors.hrm.pipeline.same_stage";
    public const string NoNextStage = "errors.hrm.pipeline.no_next_stage";
    public const string ActionsMissing = "errors.hrm.pipeline.actions_missing";
    public const string ReviewPending = "errors.hrm.pipeline.review_pending";
    public const string CodeTaken = "errors.hrm.pipeline.code_taken";
    public const string StagesInvalid = "errors.hrm.pipeline.stages_invalid";
    public const string ReasonUnknown = "errors.hrm.application.reason_unknown";
    public const string NotRejected = "errors.hrm.application.not_rejected";
    public const string AlreadyFinal = "errors.hrm.application.already_final";
    public const string InterviewTimes = "errors.hrm.interview.times_invalid";
    public const string PanelInvalid = "errors.hrm.interview.panel_invalid";
    public const string NotScheduled = "errors.hrm.interview.not_scheduled";
    public const string NotOnPanel = "errors.hrm.interview.not_on_panel";
    public const string TemplateInvalid = "errors.hrm.scorecard.template_invalid";
    public const string TemplateNone = "errors.hrm.scorecard.template_none";
    public const string TemplateInUse = "errors.hrm.scorecard.template_in_use";
    public const string CardSubmitted = "errors.hrm.scorecard.already_submitted";
    public const string CardIncomplete = "errors.hrm.scorecard.incomplete";
    public const string BlindHidden = "errors.hrm.scorecard.blind_hidden";
    public const string ConsentMissing = "errors.hrm.check.consent_missing";
    public const string CheckFinal = "errors.hrm.check.final";
    public const string ParseNoResume = "errors.hrm.candidate.no_resume";
    public const string ParseNotReady = "errors.hrm.candidate.resume_not_ready";
    public const string ParseNothing = "errors.hrm.candidate.nothing_to_confirm";
    public const string MergeSame = "errors.hrm.candidate.merge_same";
    public const string MergeConflict = "errors.hrm.candidate.merge_conflict";
    public const string MergeDone = "errors.hrm.candidate.merge_done";
    public const string AssessmentInvalid = "errors.hrm.assessment.invalid";
}

/// <summary>
/// What the pipeline services share: the pipeline that serves a posting, what is known about an application when its stage is judged, the stage history and
/// automatic rejection (slice S1.66b, FR-HRM-REC-05). It never opens a transaction: the caller's own work and this one commit or roll back together.
/// </summary>
internal sealed class ApplicationFlow(HrmDbContext db, IClock clock, Erp.BuildingBlocks.Application.Security.ICurrentActor actor, ISettings settings, IDirectEmails emails)
{
    /// <summary>
    /// The pipeline that serves a posting: the active one of the company named for the posting's job type, else the company's default; none when the company has set
    /// up none. Retired stages are returned too (an application may still stand in one), the caller filters by <c>Active</c>.
    /// </summary>
    public async Task<(Pipeline? Pipeline, List<PipelineStage> Stages)> PipelineOfAsync(JobPosting posting, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(posting);
        var pipelines = await db.Set<Pipeline>().AsNoTracking().Where(p => p.CompanyId == posting.CompanyId && p.IsActive && !p.IsDeleted).ToListAsync(ct).ConfigureAwait(false);
        var pipeline = pipelines.FirstOrDefault(p => p.EmploymentType != null && p.EmploymentType == posting.EmploymentType) ?? pipelines.FirstOrDefault(p => p.IsDefault);
        if (pipeline is null)
        {
            return (null, []);
        }

        var stages = await db.Set<PipelineStage>().AsNoTracking().Where(s => s.PipelineId == pipeline.Id).OrderBy(s => s.SortOrder).ThenBy(s => s.Id).ToListAsync(ct).ConfigureAwait(false);
        return (pipeline, stages);
    }

    public static IReadOnlyList<StageRule> Rules(IEnumerable<PipelineStage> stages) =>
        [.. stages.Select(s => new StageRule(s.Id, s.Code, s.SortOrder, Actions(s), s.AutoReject?.RootElement.Clone(), s.Active))];

    public static IReadOnlyList<string> Actions(PipelineStage s) =>
        s.RequiredActions is { } doc && doc.RootElement.ValueKind == JsonValueKind.Array ? [.. doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)] : [];

    /// <summary>What is known about the application, read in a handful of queries (see <see cref="ApplicationFacts"/>).</summary>
    public async Task<ApplicationFacts> FactsAsync(JobApplication a, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(a);
        var interviews = await db.Set<Interview>().AsNoTracking().Where(i => i.ApplicationId == a.Id).Select(i => new { i.Id, i.Status }).ToListAsync(ct).ConfigureAwait(false);
        var live = interviews.Where(i => i.Status != "cancelled").Select(i => i.Id).ToHashSet();
        var cards = await db.Set<Scorecard>().AsNoTracking().Where(c => c.ApplicationId == a.Id).Select(c => new { c.InterviewId, c.Status, c.Overall }).ToListAsync(ct).ConfigureAwait(false);
        var counted = cards.Where(c => live.Contains(c.InterviewId)).ToList();
        var submitted = counted.Where(c => c.Status == "submitted").ToList();
        var assessments = await db.Set<Assessment>().AsNoTracking().Where(x => x.ApplicationId == a.Id).OrderByDescending(x => x.ReceivedAt).Select(x => new { x.Score, x.MaxScore }).ToListAsync(ct).ConfigureAwait(false);
        var scored = assessments.FirstOrDefault(x => x.Score != null && x.MaxScore is > 0);
        var checkDone = await db.Set<ReferenceCheck>().AsNoTracking().AnyAsync(c => c.ApplicationId == a.Id && c.Status == "completed", ct).ConfigureAwait(false);
        return new ApplicationFacts(
            ReviewResolved: !(a.ReviewNeeded && a.ReviewedAt == null),
            InterviewCompleted: interviews.Any(i => i.Status == "completed"),
            SubmittedScorecards: submitted.Count,
            OpenScorecards: counted.Count - submitted.Count,
            AssessmentReceived: assessments.Count > 0,
            ReferenceCheckCompleted: checkDone,
            ScorecardAverage: submitted.Count == 0 ? null : decimal.Round(submitted.Average(c => c.Overall ?? 0), 4, MidpointRounding.AwayFromZero),
            AssessmentFraction: scored is null ? null : decimal.Round(scored.Score!.Value / scored.MaxScore!.Value, 4, MidpointRounding.AwayFromZero));
    }

    /// <summary>Adds one line of the stage history (tracked; the caller saves).</summary>
    public ApplicationStageHistory History(JobApplication a, string kind, Guid? from, Guid? to, string? reasonCode, string? reason, object? rule)
    {
        ArgumentNullException.ThrowIfNull(a);
        var now = clock.UtcNow;
        var row = new ApplicationStageHistory
        {
            Id = Guid.CreateVersion7(now),
            ApplicationId = a.Id,
            FromStageId = from,
            ToStageId = to,
            Kind = kind,
            ReasonCode = reasonCode,
            Reason = reason,
            Rule = rule is null ? null : RecruitmentSupport.Doc(rule),
            At = now,
            CreatedAt = now,
            CreatedBy = actor.UserId,
        };
        db.Add(row);
        return row;
    }

    /// <summary>
    /// Rejects the application by the rule of the stage it stands in, when its pipeline switched automatic rejection on and the rule fires on what is known now
    /// (REC-05). The history names the rule and the figure it saw. Returns true when the application was rejected (tracked; the caller saves).
    /// </summary>
    public async Task<bool> AutoRejectAsync(JobApplication a, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(a);
        if (a.Status != RecruitmentCodes.Active)
        {
            return false;
        }

        var posting = await db.Set<JobPosting>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == a.PostingId, ct).ConfigureAwait(false);
        if (posting is null)
        {
            return false;
        }

        var (pipeline, stages) = await PipelineOfAsync(posting, ct).ConfigureAwait(false);
        if (pipeline is not { AutoRejectEnabled: true })
        {
            return false;
        }

        var stage = PipelineRules.Effective(Rules(stages), a.StageId);
        if (stage?.AutoReject is null)
        {
            return false;
        }

        var hit = PipelineRules.EvaluateAutoReject(stage.AutoReject, await FactsAsync(a, ct).ConfigureAwait(false));
        if (hit is null)
        {
            return false;
        }

        var now = clock.UtcNow;
        a.Status = RecruitmentCodes.Rejected;
        a.RejectReasonCode = hit.ReasonCode;
        a.DispositionReason = "auto_reject";
        EmploymentApplier.Bump(a, now, actor.UserId);
        History(a, PipelineCodes.AutoReject, stage.Id, null, hit.ReasonCode, null, new { metric = hit.Metric, op = hit.Op, value = hit.Threshold, seen = hit.Seen });
        await TellRejectedAsync(a, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Tells a candidate that they were not chosen (G15, R-3534; FR-HRM-REC-05), in the transaction of the rejection: the job's title and never a reason. Nothing is sent while the company has
    /// switched the message off, or to a candidate whose data was erased, and nothing twice for one application (R-3577). The application is tracked; the caller saves.
    /// </summary>
    public async Task TellRejectedAsync(JobApplication a, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(a);
        if (a.RejectionToldAt is not null)
        {
            return;
        }

        if ((await settings.GetAsync(HrmSettingKeys.HrmRecRejectionMessage, new SettingContext(a.CompanyId, null), ct).ConfigureAwait(false)).Value.ValueKind != JsonValueKind.True)
        {
            return;
        }

        var email = await db.Set<Candidate>().AsNoTracking().Where(c => c.Id == a.CandidateId && c.AnonymisedAt == null).Select(c => c.Email).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var posting = await db.Set<JobPosting>().AsNoTracking().Where(p => p.Id == a.PostingId).Select(p => new { p.Title, p.Language }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(email) || posting is null)
        {
            return;
        }

        var transaction = db.Database.CurrentTransaction?.GetDbTransaction() ?? throw new InvalidOperationException("The candidate's message is queued in the rejection's transaction.");
        await emails.QueueAsync(new DirectEmail(email, RecruitmentNames.NotSelectedEvent, a.CompanyId, posting.Language is "ur" ? "ur" : "en",
            new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["posting_title"] = JsonSerializer.SerializeToElement(posting.Title) }), transaction, ct).ConfigureAwait(false);
        a.RejectionToldAt = clock.UtcNow;
    }
}
