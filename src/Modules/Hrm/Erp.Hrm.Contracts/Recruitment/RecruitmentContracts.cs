namespace Erp.Hrm.Contracts.Recruitment;

/// <summary>The permissions of recruitment part a (slice S1.66 Build item 6). Reads of requisitions, postings and questions are generated; the rest is hand-written.</summary>
public static class RecruitmentPermissions
{
    public const string RequisitionsRead = "hrm.requisitions.read";
    public const string RequisitionsManage = "hrm.requisitions.manage";
    public const string RequisitionsApprove = "hrm.requisitions.approve";
    public const string PostingsRead = "hrm.job_postings.read";
    public const string PostingsManage = "hrm.job_postings.manage";
    public const string CandidatesRead = "hrm.candidates.read";
    public const string CandidatesRevealId = "hrm.candidates.reveal_id";
    public const string ApplicationsRead = "hrm.applications.read";
    public const string ApplicationsManage = "hrm.applications.manage";

    // Part b (slice S1.66b). The reads of pipelines, stages and scorecard templates are generated (hrm.pipelines.read, hrm.pipeline_stages.read, hrm.scorecard_templates.read).
    public const string PipelinesManage = "hrm.pipelines.manage";
    public const string ScorecardTemplatesManage = "hrm.scorecard_templates.manage";
    public const string InterviewsRead = "hrm.interviews.read";
    public const string InterviewsManage = "hrm.interviews.manage";
    public const string ScorecardsSubmit = "hrm.scorecards.submit";
    public const string ScorecardsReadAll = "hrm.scorecards.read_all";
    public const string AssessmentsRead = "hrm.assessments.read";
    public const string AssessmentsManage = "hrm.assessments.manage";
    public const string AssessmentsPush = "hrm.assessments.push";
    public const string ReferenceChecksManage = "hrm.reference_checks.manage";
    public const string ReferenceChecksReadResult = "hrm.reference_checks.read_result";
    public const string CandidatesMerge = "hrm.candidates.merge";
    public const string CandidatesMergeApprove = "hrm.candidates.merge_approve";

    /// <summary>The hand-written codes of the HR permission manifest (the two reads of requisitions and postings are generated).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [RequisitionsManage, RequisitionsApprove, PostingsManage, CandidatesRead, CandidatesRevealId, ApplicationsRead, ApplicationsManage,
        PipelinesManage, ScorecardTemplatesManage, InterviewsRead, InterviewsManage, ScorecardsSubmit, ScorecardsReadAll, AssessmentsRead, AssessmentsManage, AssessmentsPush, ReferenceChecksManage, ReferenceChecksReadResult,
        CandidatesMerge, CandidatesMergeApprove];
}

/// <summary>Codes recruitment shares with the kernel and the web (slice S1.66a).</summary>
public static class RecruitmentNames
{
    public const string Entitlement = "hrm.recruitment";
    public const string RequisitionDocumentType = "hrm.requisition";
    public const string RequisitionNumberType = "hrm.requisition_no";
    public const string ApplicationOwnerType = "hrm.applications";
    public const string CodeEvent = "hrm.candidate.code";
    public const string ReceivedEvent = "hrm.candidate.application_received";

    // Part b (slice S1.66b): e-mails to a candidate (direct) and the notices to the panel, and the daily reminder job.
    public const string InterviewInvitedEvent = "hrm.candidate.interview_invited";
    public const string InterviewCancelledEvent = "hrm.candidate.interview_cancelled";
    public const string StageUpdateEvent = "hrm.candidate.stage_update";
    public const string PanelInvitedEvent = "hrm.interview.panel_invited";
    public const string PanelChangedEvent = "hrm.interview.panel_changed";
    public const string PanelReminderEvent = "hrm.interview.reminder";
    public const string InterviewReminderJob = "hrm.interview_reminders";
    public const string AssessmentOwnerType = "hrm.assessments";
    public const string ReferenceOwnerType = "hrm.reference_checks";
    public const string MergeKind = "hrm.candidate.merge";

    /// <summary>The request header that carries a candidate's session (never a cookie, so a candidate page cannot be driven by another site).</summary>
    public const string SessionHeader = "X-Candidate-Session";
}
