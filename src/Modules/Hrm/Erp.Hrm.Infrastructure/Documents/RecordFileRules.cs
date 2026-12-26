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
    public static FieldCatalog BenefitClaims { get; } = Of(BenefitClaimAccess.Fields, "file_ids", Restricted);

    public static FieldCatalog LeaveRequests { get; } = Of(LeaveRequestAccess.Fields, "file_ids", Personal);

    public static FieldCatalog AttendanceExceptions { get; } = Of(AttendanceExceptionAccess.Fields, "file_ids", Personal);

    public static FieldCatalog RegularizationRequests { get; } = Of(RegularizationRequestAccess.Fields, "file_ids", Personal);

    public static FieldCatalog DutyRequests { get; } = Of(DutyRequestAccess.Fields, "file_ids", Personal);

    public static FieldCatalog TaxDeclarations { get; } = Of(TaxDeclarationAccess.Fields, Files, Personal);

    public static FieldCatalog TaxElections { get; } = Of(TaxElectionAccess.Fields, "file_ids", Personal);

    public static FieldCatalog PreviousEmployerIncome { get; } = Of(PreviousEmployerIncomeAccess.Fields, "file_id", Personal);

    public static FieldCatalog StatutoryReturns { get; } = Of(StatutoryReturnAccess.Fields, "file_id", Personal);

    /// <summary>Evidence on the items of a checklist: judged on the checklist, whose scope says who may read it.</summary>
    public static FieldCatalog Checklists { get; } = Of(ChecklistAccess.Fields, Files, Personal);

    public static FieldCatalog Goals { get; } = Of(GoalAccess.Fields, Files, Personal);

    public static FieldCatalog LearningRecords { get; } = Of(LearningRecordAccess.Fields, "certificate_file_id", Personal);

    public static FieldCatalog IdCards { get; } = Of(IdCardAccess.Fields, "file_id", Personal);

    public static FieldCatalog PersonPhotos { get; } = Of(PersonAccess.Fields, "photo_file_id", Personal);

    public static FieldCatalog Applications { get; } = Of(ApplicationAccess.Fields, Files, Personal);

    public static FieldCatalog Assessments { get; } = Of(AssessmentAccess.Fields, Files, Personal);

    public static FieldCatalog ReferenceChecks { get; } = Of(ReferenceCheckAccess.Fields, Files, Restricted);

    public static FieldCatalog ParallelRuns { get; } = Of(ParallelRunAccess.Fields, "file_id", Personal);

    /// <summary>Receipts somebody marked sensitive; an ordinary receipt is a paper of the company's spending.</summary>
    public static FieldCatalog ExpenseClaims { get; } = Of(ExpenseClaimAccess.Fields, Files, Personal);

    /// <summary>Every record above, for the comparison of roles (S1.84b, R-2291). After the entries: static members are made in their order.</summary>
    public static IReadOnlyList<FieldCatalog> All { get; } =
    [
        BenefitClaims, LeaveRequests, AttendanceExceptions, RegularizationRequests, DutyRequests, TaxDeclarations,
        TaxElections, PreviousEmployerIncome, StatutoryReturns, Checklists, Goals, LearningRecords,
        IdCards, PersonPhotos, Applications, Assessments, ReferenceChecks, ParallelRuns,
        ExpenseClaims,
    ];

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

    private static FieldCatalog Of(FieldCatalog record, string key, string fieldClass) => new(record.Resource, [new FieldInfo(key, "RecordFiles", fieldClass)]);
}
