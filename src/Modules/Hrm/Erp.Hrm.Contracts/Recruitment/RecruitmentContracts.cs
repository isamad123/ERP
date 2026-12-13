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

    /// <summary>The hand-written codes of the HR permission manifest (the two reads of requisitions and postings are generated).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [RequisitionsManage, RequisitionsApprove, PostingsManage, CandidatesRead, CandidatesRevealId, ApplicationsRead, ApplicationsManage];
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

    /// <summary>The request header that carries a candidate's session (never a cookie, so a candidate page cannot be driven by another site).</summary>
    public const string SessionHeader = "X-Candidate-Session";
}
