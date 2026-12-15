namespace Erp.Hrm.Contracts.Relations;

/// <summary>
/// The permissions of employee-relations cases (slice S1.72a; FR-HRM-ERL-01 to -03, BR-14, R-1192). Every one is hand-written: the case tables have no generated API.
/// A case is opened through <see cref="Create"/> (HR intake, any type) or <see cref="Raise"/> (an employee about their own matter, where the type allows it); it is
/// read and worked on only by its declared members (<see cref="MemberAccess"/>, which no role grants: the case's team list does) and read by designated auditors
/// (<see cref="Audit"/>, held by no baseline role, every read access-logged). No data scope applies to a case (R-1192).
/// </summary>
public static class CasePermissions
{
    public const string TypesManage = "hrm.case_types.manage";
    public const string Create = "hrm.cases.create";
    public const string Raise = "hrm.cases.raise";

    /// <summary>The access a case's team list gives its declared members (R-1192): checked by membership, never held by a role.</summary>
    public const string MemberAccess = "hrm.cases.member_access";

    /// <summary>The designated auditor: reads every case of the companies of the grant, read only, every read access-logged; no export (R-1192).</summary>
    public const string Audit = "hrm.cases.audit";

    /// <summary>The codes of the HR permission manifest this slice adds.</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [TypesManage, Create, Raise, MemberAccess, Audit];
}

/// <summary>Codes employee-relations cases share with the kernel and the web (slice S1.72a).</summary>
public static class CaseNames
{
    /// <summary>The D-24 catalogue key of employee relations (spec 14; R-1190).</summary>
    public const string Entitlement = "hrm.relations";
    public const string DecisionDocumentType = "hrm.case_decision";
    public const string NumberType = "hrm.case_no";

    /// <summary>The owner type of a case's files (kernel attachments; every file is sensitive and held once a note carries it).</summary>
    public const string OwnerType = "hrm.cases";

    public const string AggregateType = "hrm.case";
    public const string Resource = "hrm.cases";

    /// <summary>The purpose under which a case's summary is sealed with the customer's data key.</summary>
    public const string SummaryPurpose = "hrm.cases.summary";

    /// <summary>The purpose under which a note's body is sealed with the customer's data key.</summary>
    public const string NoteBodyPurpose = "hrm.case_notes.body";

    /// <summary>The neutral notice to members: "a case needs your attention" with the case number and a link, never a name (Build item 6).</summary>
    public const string AttentionEvent = "hrm.case.attention";

    /// <summary>The neutral notice that the current stage's deadline passed (Build item 4); never an outcome.</summary>
    public const string DeadlineEvent = "hrm.case.deadline_passed";

    /// <summary>The security event of a broken note chain (Build item 3).</summary>
    public const string ChainBrokenEvent = "hrm.case.chain_broken";

    /// <summary>The suffix of a sensitive case's notices (S1.72b, Build item 9): their text names no case number.</summary>
    public const string SensitiveSuffix = "_sensitive";

    /// <summary>The template entity of a case's documents (S1.72b, Build item 8): a document is made of one note (notice, hearing, decision or appeal).</summary>
    public const string NoteEntity = "hrm.case_notes";

    /// <summary>The owner type of an approved case export's file (S1.72b, Build item 12): read by the person who asked, while it has not expired.</summary>
    public const string ExportOwnerType = "hrm.case_exports";

    /// <summary>The job that destroys the content of closed cases after their retention (S1.72b, Build item 12).</summary>
    public const string RetentionJob = "hrm.case_retention";

    /// <summary>The held change of a case type while <c>hrm.erl.case_types_need_approval</c> is on (S1.72b, review S1.72 L6).</summary>
    public const string TypeChangeKind = "hrm.case_type.change";

    /// <summary>The audit event of a case whose content the retention job destroyed (S1.72b): the head of its chain before the purge, numbers only.</summary>
    public const string PurgedEvent = "hrm.case.purged";

    public const string OpenedEvent = "hrm.case.opened";
    public const string DecidedEvent = "hrm.case.decided";
    public const string ClosedEvent = "hrm.case.closed";
}
