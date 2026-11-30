namespace Erp.Hrm.Contracts.Documents;

/// <summary>
/// Permissions of the employee document vault (slice S1.24a, CR-080 and CR-122; FR-HRM-DOC-01 to DOC-03). The generated writes of
/// <c>hrm.employee_documents</c> are closed: the vault service files, hands in, verifies and removes papers; the codes the generated ones had are kept.
/// What a person sees of a paper is the data scope of their grant on the table and, by the type's field class, field security (ruling Q3).
/// </summary>
public static class VaultPermissions
{
    public const string Read = "hrm.employee_documents.read";

    /// <summary>File a paper for an employment (HR for people in scope, an employee for themselves) and ask HR's request to be answered.</summary>
    public const string Create = "hrm.employee_documents.create";

    /// <summary>Change a paper's details, hand in a file, replace it (a new version).</summary>
    public const string Update = "hrm.employee_documents.update";

    /// <summary>Remove a paper from the vault (its files stay under retention).</summary>
    public const string Remove = "hrm.employee_documents.delete";

    /// <summary>Verify or reject a handed-in paper (HR; nobody verifies their own).</summary>
    public const string Verify = "hrm.employee_documents.verify";

    /// <summary>Ask one employee or a selection for a paper with a due date (FR-HRM-DOC-02).</summary>
    public const string Request = "hrm.document_requests.create";

    /// <summary>Change a document type's details (category, expiry, reminder days, field class) and add types.</summary>
    public const string ManageTypes = "hrm.document_types.manage";

    /// <summary>Every code declared in permissions.json for the vault (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Read, Create, Update, Remove, Verify, Request, ManageTypes];
}

/// <summary>Events, owner type and job codes of the vault (slice S1.24a).</summary>
public static class VaultEvents
{
    /// <summary>Owner type of a vault entry's files (<c>IAttachmentOwner</c>).</summary>
    public const string OwnerType = "hrm.employee_documents";

    public const string Requested = "hrm.document.requested";
    public const string Submitted = "hrm.document.submitted";
    public const string Verified = "hrm.document.verified";
    public const string Rejected = "hrm.document.rejected";
    public const string Overdue = "hrm.document.overdue";
    public const string OverdueHr = "hrm.document.overdue_hr";
    public const string Expiring = "hrm.document.expiring";
    public const string ExpiringHr = "hrm.document.expiring_hr";

    public const string ExpiryJob = "hrm.document_expiry_reminders";
    public const string OverdueJob = "hrm.document_requests_due";

    /// <summary>The option list of document types (system list, CR-122).</summary>
    public const string TypeList = "hrm.document_types";
}

/// <summary>Statuses of a vault entry (the data design lists them).</summary>
public static class VaultStatuses
{
    public const string Requested = "requested";
    public const string Submitted = "submitted";
    public const string Verified = "verified";
    public const string Rejected = "rejected";
    public const string Expired = "expired";
    public const string Removed = "removed";
}

/// <summary>Error titles of the vault (localization keys, <c>Documents/Localization/documents.*.json</c>).</summary>
public static class VaultErrors
{
    public const string TypeUnknown = "errors.hrm.documents.type_unknown";
    public const string TypeRequired = "errors.hrm.documents.type_required";
    public const string DateOrder = "errors.hrm.documents.date_order";
    public const string ExpiryRequired = "errors.hrm.documents.expiry_required";
    public const string DueRequired = "errors.hrm.documents.due_required";
    public const string DueInPast = "errors.hrm.documents.due_in_past";
    public const string NoFile = "errors.hrm.documents.no_file";
    public const string FileNotClean = "errors.hrm.documents.file_not_clean";
    public const string FileNotAllowed = "errors.hrm.documents.file_not_allowed";
    public const string FileTooLarge = "errors.hrm.documents.file_too_large";
    public const string FileNotSensitive = "errors.hrm.documents.file_not_sensitive";
    public const string WrongStatus = "errors.hrm.documents.wrong_status";
    public const string OwnPaper = "errors.hrm.documents.own_paper";
    public const string ReasonRequired = "errors.hrm.documents.reason_required";
    public const string SelectionEmpty = "errors.hrm.documents.selection_empty";
    public const string SelectionTooLarge = "errors.hrm.documents.selection_too_large";
    public const string AlreadyRequested = "errors.hrm.documents.already_requested";
    public const string EmploymentClosed = "errors.hrm.documents.employment_closed";
    public const string NoteTooLong = "errors.hrm.documents.note_too_long";
    public const string AttributesInvalid = "errors.hrm.documents.attributes_invalid";
}

/// <summary>A document type as the vault shows it (an item of the option list <c>hrm.document_types</c>).</summary>
public sealed record DocumentTypeView(
    string Code,
    IReadOnlyDictionary<string, string> Label,
    string Category,
    bool Expires,
    IReadOnlyList<int>? ReminderDays,
    string FieldClass,
    bool HrOnly,
    bool IsActive,
    bool IsSystem,
    Guid ItemId,
    long RowVersion);

/// <summary>A change of a document type's details; the label is the customer's own (English required).</summary>
public sealed record DocumentTypeWrite(
    string? Code,
    string? LabelEn,
    string? LabelUr,
    string? Category,
    bool? Expires,
    IReadOnlyList<int>? ReminderDays,
    string? FieldClass,
    bool? HrOnly,
    bool? IsActive,
    long? RowVersion);

/// <summary>One vault entry as the API shows it. <see cref="File"/> is the current file's id; it is empty before a file is handed in.</summary>
public sealed record VaultEntry(
    Guid Id,
    Guid EmploymentId,
    string EmployeeNo,
    string? EmployeeName,
    string DocumentType,
    IReadOnlyDictionary<string, string> TypeLabel,
    string Category,
    string FieldClass,
    string Status,
    string? Title,
    DateOnly? IssueDate,
    DateOnly? ExpiryDate,
    DateOnly? RequestedDueDate,
    string? RequestNote,
    string? RejectedReason,
    Guid? FileId,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? VerifiedAt,
    bool Overdue,
    int? ExpiresInDays,
    long RowVersion);

/// <summary>A page of vault entries.</summary>
public sealed record VaultPage(IReadOnlyList<VaultEntry> Items, int Total);

/// <summary>Filters of the vault list. <see cref="Mine"/> lists the caller's own papers (the employee's page).</summary>
public sealed record VaultQuery(Guid? EmploymentId, string? Status, string? DocumentType, bool? Overdue, bool? ExpiringSoon, bool Mine, int Page, int PageSize);

/// <summary>File a paper for an employment: the entry is opened here, then the file is attached through the file API and handed in.</summary>
public sealed record VaultCreate(Guid? EmploymentId, string? DocumentType, string? Title, DateOnly? IssueDate, DateOnly? ExpiryDate);

/// <summary>Hand in the entry's current file with its dates (the file was attached to the entry through the file API).</summary>
public sealed record VaultSubmit(string? Title, DateOnly? IssueDate, DateOnly? ExpiryDate, long? RowVersion);

/// <summary>Reject a handed-in paper with HR's reason.</summary>
public sealed record VaultReject(string? Reason, long? RowVersion);

/// <summary>Verify a handed-in paper.</summary>
public sealed record VaultVerify(long? RowVersion);

/// <summary>Ask for a paper from one employee or a selection with a due date.</summary>
public sealed record DocumentRequestInput(IReadOnlyList<Guid>? EmploymentIds, string? DocumentType, DateOnly? DueDate, string? Note);

/// <summary>The answer to a request: the entries made, and the employments that already had an open request of the type.</summary>
public sealed record DocumentRequestResult(IReadOnlyList<Guid> Created, IReadOnlyList<Guid> Skipped);
