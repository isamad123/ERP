using System.Text.Json;

namespace Erp.Hrm.Contracts.Letters;

/// <summary>
/// Permissions of letters (slice S1.24b, CR-080 detail; FR-HRM-DOC-04, -05, -07, -08). The generated writes and reads of <c>hrm.employee_letters</c> are closed: the letter service
/// makes, approves, issues, cancels and reissues letters; the codes the generated ones had (read, create, update) are kept. A letter with a salary-class merge field also needs
/// <see cref="Salary"/> in the employee's data scope, and the field rules of the salary, to be made, listed, opened or approved (FR-HRM-DOC-08, R-3302); the kernel's template right <c>doc.templates.generate_salary</c> is asked again when the PDF is made.
/// </summary>
public static class LetterPermissions
{
    public const string Read = "hrm.employee_letters.read";

    /// <summary>Draft a letter for an employment in scope and change a draft.</summary>
    public const string Create = "hrm.employee_letters.create";

    /// <summary>Send a draft for approval, or issue it when its type needs none (the code the generated update had).</summary>
    public const string Update = "hrm.employee_letters.update";

    /// <summary>Issue an approved letter: number, PDF, e-mail.</summary>
    public const string Issue = "hrm.employee_letters.issue";

    /// <summary>Cancel a letter (an issued one keeps its number as void) and reissue it.</summary>
    public const string Cancel = "hrm.employee_letters.cancel";

    /// <summary>The employee's own "I have read and accept" of an issued letter.</summary>
    public const string Acknowledge = "hrm.employee_letters.acknowledge";

    /// <summary>The letter request service of self-service (S1.26): ask for one's own letter of a self-service type.</summary>
    public const string Request = "hrm.letter_requests.create";

    /// <summary>Change a letter type's settings (approval, self-service, merge fields, events).</summary>
    public const string ManageTypes = "hrm.letter_types.manage";

    /// <summary>The salary right a letter with a salary-class merge field needs (S1.34b; the ruling's "payroll view").</summary>
    public const string Salary = "hrm.pay.compensation.read";

    /// <summary>Every code declared in permissions.json for letters (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Read, Create, Update, Issue, Cancel, Acknowledge, Request, ManageTypes];
}

/// <summary>Owner type, document type, option list, number type, events and settings of letters (slice S1.24b).</summary>
public static class LetterEvents
{
    /// <summary>Owner type of a letter's files and of its generated PDF (<c>IAttachmentOwner</c>, template entity type).</summary>
    public const string OwnerType = "hrm.employee_letters";

    /// <summary>The document type a letter that needs approval is sent under (workflow).</summary>
    public const string DocumentType = "hrm.letter";

    /// <summary>The document type of a letter that states the salary (G9, R-3303): decided by payroll, since the HR administrator may not see it.</summary>
    public const string SalaryDocumentType = "hrm.salary_letter";

    /// <summary>The option list of letter types (system list, CR-080).</summary>
    public const string TypeList = "hrm.letter_types";

    /// <summary>The numbering document type (gap-free, given at issue).</summary>
    public const string NumberType = "hrm.letter_no";

    /// <summary>The code of the template of a letter type: <c>letter_</c> and the type's code.</summary>
    public const string TemplatePrefix = "letter_";

    public const string Approved = "hrm.letter.approved";
    public const string Issued = "hrm.letter.issued";
    public const string Acknowledged = "hrm.letter.acknowledged";
    public const string Cancelled = "hrm.letter.cancelled";
    public const string Requested = "hrm.letter.requested";

    /// <summary>An employee asked for a letter that states the salary: told to payroll, since the HR administrator may not see it (G9, R-3304).</summary>
    public const string SalaryRequested = "hrm.letter.salary_requested";

    /// <summary>Company setting: e-mail an issued letter to the employee (a link to sign in and download, never the file; default on).</summary>
    public const string EmailSetting = "hrm.letters.email_on_issue";

    /// <summary>Company setting: the language of a letter when the request names none (en or ur).</summary>
    public const string LanguageSetting = "hrm.letters.default_language";
}

/// <summary>Statuses of a letter (the data design lists them).</summary>
public static class LetterStatuses
{
    public const string Draft = "draft";
    public const string PendingApproval = "pending_approval";
    public const string Approved = "approved";
    public const string Issued = "issued";
    public const string Acknowledged = "acknowledged";
    public const string Cancelled = "cancelled";
}

/// <summary>Error titles of letters (localization keys, <c>Documents/Localization/documents.*.json</c>).</summary>
public static class LetterErrors
{
    public const string TypeUnknown = "errors.hrm.letters.type_unknown";
    public const string TypeRequired = "errors.hrm.letters.type_required";
    public const string LanguageInvalid = "errors.hrm.letters.language_invalid";
    public const string NoTemplate = "errors.hrm.letters.no_template";
    public const string WrongStatus = "errors.hrm.letters.wrong_status";

    /// <summary>The letter is about the caller, through whichever employment of theirs (R-3524).</summary>
    public const string OwnLetter = "errors.hrm.letters.own_letter";
    public const string NeedsApproval = "errors.hrm.letters.needs_approval";
    public const string NotApproved = "errors.hrm.letters.not_approved";
    public const string ReasonRequired = "errors.hrm.letters.reason_required";
    public const string NotSelfService = "errors.hrm.letters.not_self_service";
    public const string EmploymentClosed = "errors.hrm.letters.employment_closed";
    public const string NoEvent = "errors.hrm.letters.no_event";
    public const string EventHasNoLetter = "errors.hrm.letters.event_has_no_letter";
    public const string NotYours = "errors.hrm.letters.not_yours";
    public const string RenderFailed = "errors.hrm.letters.render_failed";

    /// <summary>The letter states the salary and the caller may not see this person's (G9, R-3302).</summary>
    public const string SalaryRight = "errors.hrm.letters.salary_right";

    /// <summary>The letter must state a salary and none with an amount is recorded (R-3301).</summary>
    public const string NoSalary = "errors.hrm.letters.no_salary";

    /// <summary>The leaver has accepted the final settlement the letter belongs to (R-3521).</summary>
    public const string SettlementAccepted = "errors.hrm.letters.settlement_accepted";

    /// <summary>The letter must state the salary and its text prints none (R-3522).</summary>
    public const string SalaryNotPrinted = "errors.hrm.letters.salary_not_printed";

    /// <summary>A salary the letter prints changed since the draft was made (R-3305).</summary>
    public const string SalaryChanged = "errors.hrm.letters.salary_changed";

    /// <summary>Whoever approves a letter that states the salary must be able to read it (R-3303).</summary>
    public const string ApproverSalaryRight = "errors.hrm.letters.approver_salary_right";

    /// <summary>A type HR alone handles states no salary (R-3353).</summary>
    public const string HrOnlyNoSalary = "errors.hrm.letters.hr_only_no_salary";

    public const string TextRequired = "errors.hrm.letters.text_required";
    public const string TextTooLong = "errors.hrm.letters.text_too_long";
    public const string TextNotPrinted = "errors.hrm.letters.text_not_printed";
    public const string FileGone = "errors.hrm.letters.file_gone";
}

/// <summary>Option-list attributes of a letter type (the item's <c>attributes</c> document).</summary>
public static class LetterTypeAttributes
{
    /// <summary>True: a letter of the type is approved through the workflow before it is issued.</summary>
    public const string NeedsApproval = "needsApproval";

    /// <summary>True: an employee may ask for it through the letter request service and it is made at once (needs no approval).</summary>
    public const string SelfService = "selfService";

    /// <summary>The merge fields (paths) the type's letters freeze; absent: every general and personal field of the catalogue (never a salary field).</summary>
    public const string Fields = "fields";

    /// <summary>Employment event kinds that propose a letter of this type (FR-HRM-DOC-07).</summary>
    public const string EventKinds = "eventKinds";

    /// <summary>Whether a letter of the type states the person's salary (<see cref="LetterSalaryRules"/>, G9, R-3301); absent: only when it declares a salary field of its own.</summary>
    public const string Salary = "salary";

    /// <summary>True: a letter of the type says nothing without the maker's own words (a warning), so it is not sent or issued without them (R-3306).</summary>
    public const string NeedsText = "needsText";

    /// <summary>Who makes and reads letters of the type (<see cref="LetterHandlers"/>, X3, R-3353); absent: HR, and payroll where it states a salary.</summary>
    public const string HandledBy = "handledBy";
}

/// <summary>Who handles a letter type (X3, CR-263, R-3353).</summary>
public static class LetterHandlers
{
    /// <summary>HR alone, whatever the letter says: letters about discipline. Such a type states no salary, so payroll neither makes, reads nor approves it.</summary>
    public const string Hr = "hr";

    /// <summary>HR; and whoever makes salary letters, where the letter states a salary.</summary>
    public const string HrAndPayroll = "hr_and_payroll";

    public static IReadOnlyList<string> All { get; } = [Hr, HrAndPayroll];
}

/// <summary>How a letter type states the salary (G9, CR-235, R-3301).</summary>
public static class LetterSalaryRules
{
    public const string None = "none";

    /// <summary>With the salary when the maker may see it for this person, else without it.</summary>
    public const string Optional = "optional";

    /// <summary>Never without the salary: only somebody who may see it makes the letter.</summary>
    public const string Required = "required";

    public static IReadOnlyList<string> All { get; } = [None, Optional, Required];
}

/// <summary>A letter type (an item of the option list <c>hrm.letter_types</c>) with what the letter service derives from it.</summary>
public sealed record LetterTypeView(
    string Code,
    IReadOnlyDictionary<string, string> Label,
    bool NeedsApproval,
    bool SelfService,
    IReadOnlyList<string> Fields,
    IReadOnlyList<string> EventKinds,
    bool ContainsSalary,
    bool IsActive,
    bool IsSystem,
    Guid ItemId,
    long RowVersion,
    string Salary = LetterSalaryRules.None,
    bool NeedsText = false,
    bool OwnSalaryFields = false,
    string HandledBy = LetterHandlers.HrAndPayroll);

/// <summary>Adds a letter type (no code in the route) or changes one.</summary>
public sealed record LetterTypeWrite(string? Code, IReadOnlyDictionary<string, string>? Label, bool? NeedsApproval, bool? SelfService, IReadOnlyList<string>? Fields, IReadOnlyList<string>? EventKinds, bool? IsActive, long? RowVersion, string? Salary = null, bool? NeedsText = null, string? HandledBy = null);

/// <summary>One letter as the list and the screens show it. <c>Data</c> is the frozen merge values (omitted from lists). <c>CancelOnly</c>: a draft that states a salary the reader may not see; it does not open, and only cancelling it is possible (R-3521).</summary>
public sealed record LetterEntry(
    Guid Id,
    Guid EmploymentId,
    string? EmployeeNo,
    string? EmployeeName,
    string LetterType,
    IReadOnlyDictionary<string, string> TypeLabel,
    string? LetterNo,
    string Status,
    string? Language,
    bool ContainsSalary,
    bool NeedsApproval,
    DateTimeOffset? IssuedAt,
    DateTimeOffset? EmailedAt,
    DateTimeOffset? AcknowledgedAt,
    DateTimeOffset? CancelledAt,
    string? CancelReason,
    Guid? ReplacesLetterId,
    Guid? FileId,
    Guid? WorkflowInstanceId,
    string? SourceType,
    Guid? SourceId,
    DateTimeOffset CreatedAt,
    long RowVersion,
    bool CancelOnly = false);

/// <summary>One letter with its frozen merge values (nested by path; a salary letter's values are shown only to those who may open it).</summary>
public sealed record LetterDetail(LetterEntry Letter, JsonElement Data, Guid? GeneratedDocumentId = null);

/// <summary>A page of letters.</summary>
public sealed record LetterPage(IReadOnlyList<LetterEntry> Items, int Total);

/// <summary>The query of the letter list. <c>Mine</c>: only the caller's own letters (issued or later), the employee's page.</summary>
public sealed record LetterQuery(Guid? EmploymentId, string? Status, string? LetterType, bool Mine, bool ToAcknowledge, int Page, int PageSize);

/// <summary>A new draft: the person, the type, the language (en or ur; absent: the company's default), the employment event that proposed it (optional), the maker's own words (optional, G9).</summary>
public sealed record LetterDraftInput(Guid EmploymentId, string LetterType, string? Language, Guid? SourceEventId, string? Text = null);

/// <summary>The maker's own words of a draft (G9, R-3306); empty takes them away.</summary>
public sealed record LetterTextEdit(string? Text, long? RowVersion);

/// <summary>Cancels a letter; the reason is kept with it. <c>Reissue</c> drafts a new letter for the same person and type that points back to this one.</summary>
public sealed record LetterCancel(string? Reason, bool Reissue, long? RowVersion);

/// <summary>The row version a decision or action was read against.</summary>
public sealed record LetterAction(long? RowVersion);

/// <summary>
/// The answer of the letter service contract. <c>Status</c> is the letter's status after the call (a letter that needs approval is <c>pending_approval</c>,
/// a self-service one is <c>issued</c>); <c>Error</c> is a localization key when the call was refused.
/// </summary>
public sealed record LetterResult(bool Succeeded, Guid? LetterId, string? Status, string? Error, IReadOnlyList<string> Fields)
{
    public static LetterResult Ok(Guid id, string status) => new(true, id, status, null, []);

    public static LetterResult Refused(string error, IReadOnlyList<string>? fields = null) => new(false, null, null, error, fields ?? []);
}

/// <summary>
/// The letter service as other modules and self-service use it (slice S1.24b; FR-HRM-DOC-07; used by S1.25 onboarding and S1.26 self-service). In-process only. Every call
/// applies the caller's permissions, data scope and the salary rule exactly as the endpoints do; a refusal is a <see cref="LetterResult"/> with an error key, never an exception.
/// </summary>
public interface IEmployeeLetters
{
    /// <summary>
    /// Drafts a letter of a type for an employment (the caller needs <see cref="LetterPermissions.Create"/> and the employment in scope): the merge values are frozen into the draft.
    /// </summary>
    Task<LetterResult> DraftAsync(LetterDraftInput input, CancellationToken cancellationToken);

    /// <summary>The letter an employment event proposes (a promotion letter for a promotion): drafts the letter type whose <c>eventKinds</c> lists the event's kind.</summary>
    Task<LetterResult> ProposeForEventAsync(Guid employmentEventId, string? language, CancellationToken cancellationToken);

    /// <summary>
    /// The letter request service of self-service (FR-HRM-DOC-07): the caller asks for their own letter. A type marked "self-service, no approval" is made, numbered and issued at once;
    /// any other type is drafted for HR (the event <c>hrm.letter.requested</c> tells HR) and answers status <c>draft</c>.
    /// </summary>
    Task<LetterResult> RequestAsync(string letterType, string? language, CancellationToken cancellationToken);

    /// <summary>Sends a draft for approval (the type needs it) or issues it (the type needs none); an approved letter is issued with <c>IssueAsync</c>.</summary>
    Task<LetterResult> SubmitAsync(Guid letterId, long? rowVersion, CancellationToken cancellationToken);

    /// <summary>Gives an approved (or approval-free draft) letter its gap-free number, makes and stores the PDF and e-mails the employee.</summary>
    Task<LetterResult> IssueAsync(Guid letterId, long? rowVersion, CancellationToken cancellationToken);
}

/// <summary>The frozen merge values of a letter as a JSON document (nested by path).</summary>
public static class LetterData
{
    public static JsonElement Empty { get; } = JsonDocument.Parse("{}").RootElement.Clone();
}
