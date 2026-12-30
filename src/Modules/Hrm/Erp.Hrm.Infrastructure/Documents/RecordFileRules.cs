using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Generated;

namespace Erp.Hrm.Infrastructure.Documents;

/// <summary>
/// The files of a record as one field of it (slice S1.84a, R-2280; R-2002; FR-KRN-IAM-13, FR-KRN-DOC-01, GHR-02): a file owner that opens files on the strength of a reading right
/// asks here whether a role that grants the right, and whose records include this one, also shows the field. Masked counts as closed: a file cannot be half shown.
/// Each role is judged by itself, so what a person may read of their own records opens nothing of anybody else's. The person concerned, the maker, whoever decides and whoever
/// records are not asked: the owner lets them in for what they do.
/// <para>The key is the record's file column, so an administrator can name exactly it in a role's field rules; a record without one is reached by a rule for its class.</para>
/// </summary>
internal static class RecordFileRules
{
    private const string Files = "files";
    private const string Personal = "personal";
    private const string Restricted = "restricted";

    /// <summary>Bills and prescriptions: health data.</summary>
    public static FieldCatalog BenefitClaims { get; } = Column(BenefitClaimAccess.Fields, "file_ids");

    public static FieldCatalog LeaveRequests { get; } = Column(LeaveRequestAccess.Fields, "file_ids");

    public static FieldCatalog AttendanceExceptions { get; } = Column(AttendanceExceptionAccess.Fields, "file_ids");

    public static FieldCatalog RegularizationRequests { get; } = Column(RegularizationRequestAccess.Fields, "file_ids");

    public static FieldCatalog DutyRequests { get; } = Column(DutyRequestAccess.Fields, "file_ids");

    public static FieldCatalog TaxDeclarations { get; } = Of(TaxDeclarationAccess.Fields, Files, Personal);

    public static FieldCatalog TaxElections { get; } = Column(TaxElectionAccess.Fields, "file_ids");

    public static FieldCatalog PreviousEmployerIncome { get; } = Column(PreviousEmployerIncomeAccess.Fields, "file_id");

    public static FieldCatalog StatutoryReturns { get; } = Column(StatutoryReturnAccess.Fields, "file_id");

    /// <summary>Evidence on the items of a checklist: judged on the checklist, whose scope says who may read it.</summary>
    public static FieldCatalog Checklists { get; } = Of(ChecklistAccess.Fields, Files, Personal);

    public static FieldCatalog Goals { get; } = Of(GoalAccess.Fields, Files, Personal);

    public static FieldCatalog LearningRecords { get; } = Column(LearningRecordAccess.Fields, "certificate_file_id");

    public static FieldCatalog IdCards { get; } = Column(IdCardAccess.Fields, "file_id");

    public static FieldCatalog PersonPhotos { get; } = Column(PersonAccess.Fields, "photo_file_id");

    public static FieldCatalog Applications { get; } = Of(ApplicationAccess.Fields, Files, Personal);

    public static FieldCatalog Assessments { get; } = Of(AssessmentAccess.Fields, Files, Personal);

    public static FieldCatalog ReferenceChecks { get; } = Of(ReferenceCheckAccess.Fields, Files, Restricted);

    public static FieldCatalog ParallelRuns { get; } = Column(ParallelRunAccess.Fields, "file_id");

    /// <summary>Receipts: every one counts as sensitive, because a receipt may show an illness and nobody marks it (S1.84b, R-2295).</summary>
    public static FieldCatalog ExpenseClaims { get; } = Of(ExpenseClaimAccess.Fields, Files, Personal);

    /// <summary>Proof of a change of personal data: certificates of a marriage, a birth, an address (G14).</summary>
    public static FieldCatalog ChangeRequests { get; } = Of(ChangeRequestAccess.Fields, Files, Personal);

    /// <summary>Compliance filings somebody marked sensitive; an ordinary filing is a paper of the company (review L5).</summary>
    public static FieldCatalog ComplianceTasks { get; } = Of(ComplianceTaskAccess.Fields, Files, Personal);

    /// <summary>The records whose file field is no column. After the entries: static members are made in their order.</summary>
    public static IReadOnlyList<FieldCatalog> HandWritten { get; } = [TaxDeclarations, Checklists, Goals, Applications, Assessments, ReferenceChecks, ExpenseClaims, ComplianceTasks, ChangeRequests];

    /// <summary>
    /// Whether the roles granting <c>resource.action</c> whose data scope (<paramref name="scope"/>) covers the row show the record's files. The caller has checked the permission and
    /// the scope; a row no such role covers is closed.
    /// </summary>
    public static async Task<bool> ShownAsync<T>(IFieldAccess fields, FieldCatalog files, ScopeTarget<T> scope, string action, T row, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(files);
        var plan = await fields.PlanAsync(files, scope, action, null, cancellationToken).ConfigureAwait(false);
        return plan.OfCovered(row).Of(files.DesignFields[0].Key) >= FieldAccessLevel.ReadOnly;
    }

    /// <summary>The record's own file column, with the class the data design gives it.</summary>
    private static FieldCatalog Column(FieldCatalog record, string key) => new(record.Resource, [record.DesignFields.Single(f => f.Key == key && f.FieldClass is Personal or Restricted)]);

    /// <summary>A record without a file column: the field exists only here (<see cref="HandWritten"/>).</summary>
    private static FieldCatalog Of(FieldCatalog record, string key, string fieldClass) => new(record.Resource, [new FieldInfo(key, "RecordFiles", fieldClass)]);
}
