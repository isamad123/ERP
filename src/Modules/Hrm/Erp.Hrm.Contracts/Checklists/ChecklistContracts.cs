using System.Text.Json;

namespace Erp.Hrm.Contracts.Checklists;

/// <summary>
/// Permissions of checklists (slice S1.25a, CR-081 S1.25a detail; FR-HRM-ONB-01, ONB-04). The generated writes of the four checklist tables are closed: the template and checklist
/// services write them; the codes the generated writes had are kept. What a person sees of a checklist is the data scope of their grant on <c>hrm.checklists</c>; an item is also
/// seen by its owner (the user, or a holder of the item's role until someone claims it).
/// </summary>
public static class ChecklistPermissions
{
    public const string TemplatesRead = "hrm.checklist_templates.read";
    public const string TemplatesCreate = "hrm.checklist_templates.create";
    public const string TemplatesUpdate = "hrm.checklist_templates.update";
    public const string TemplatesDelete = "hrm.checklist_templates.delete";

    public const string ChecklistsRead = "hrm.checklists.read";

    /// <summary>Start a checklist for an employment (HR, choosing the template) and cancel one.</summary>
    public const string ChecklistsCreate = "hrm.checklists.create";

    public const string ChecklistsUpdate = "hrm.checklists.update";

    /// <summary>See and work the items the caller owns (every employee, manager and department holds it).</summary>
    public const string ItemsRead = "hrm.checklist_items.read";

    public const string ItemsUpdate = "hrm.checklist_items.update";

    /// <summary>Waive an item with a reason (HR; never on one's own checklist).</summary>
    public const string ItemsWaive = "hrm.checklist_items.waive";

    /// <summary>Every code declared in permissions.json for checklists (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [TemplatesCreate, TemplatesUpdate, TemplatesDelete, ChecklistsCreate, ChecklistsUpdate, ItemsRead, ItemsUpdate, ItemsWaive];
}

/// <summary>Events and job codes of checklists (slice S1.25a). Payloads are snake_case for the notification catalogue; ids only besides texts the catalogue shows.</summary>
public static class ChecklistEvents
{
    public const string AggregateType = "hrm.checklist";
    public const string ItemAggregateType = "hrm.checklist_item";

    /// <summary>Tasks were given to an owner (one event per owner or role at creation).</summary>
    public const string TaskAssigned = "hrm.checklist.task_assigned";

    /// <summary>A reminder before or on the due date of an item.</summary>
    public const string Reminder = "hrm.checklist.reminder";

    /// <summary>An item is past its due date (to HR).</summary>
    public const string Overdue = "hrm.checklist.overdue";

    /// <summary>Every item of a checklist is closed (to HR).</summary>
    public const string Completed = "hrm.checklist.completed";

    public const string RemindersJob = "hrm.checklist_reminders";

    public const string HireConsumer = "hrm.checklist_hire";
}

/// <summary>Statuses and kinds (the data design lists them).</summary>
public static class ChecklistStatuses
{
    public const string Open = "open";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";

    public const string Pending = "pending";
    public const string Done = "done";
    public const string NotApplicable = "not_applicable";
    public const string Waived = "waived";

    public const string Onboarding = "onboarding";
    public const string Offboarding = "offboarding";
}

/// <summary>The owner kinds of an item (Q3).</summary>
public static class ChecklistOwnerKinds
{
    public const string Hr = "hr";
    public const string It = "it";
    public const string Admin = "admin";
    public const string Manager = "manager";
    public const string Employee = "employee";
    public const string Finance = "finance";
    public const string Department = "department";

    public static IReadOnlyList<string> All { get; } = [Hr, It, Admin, Manager, Employee, Finance, Department];

    /// <summary>Kinds that name a role: its holders in the employee's company may claim the item.</summary>
    public static IReadOnlyList<string> RoleKinds { get; } = [Hr, It, Admin, Finance, Department];
}

/// <summary>What an item asks the person to do (slice S1.73b; FR-HRM-ONB-02, ONB-10): the data design lists the kinds. A kind in <see cref="Checkable"/> is closed only when the record it asks for exists.</summary>
public static class ChecklistActionKinds
{
    public const string Form = "form";
    public const string Document = "document";
    public const string Policy = "policy";
    public const string BankDetails = "bank_details";
    public const string Survey = "survey";
    public const string CheckIn = "check_in";

    public static IReadOnlyList<string> All { get; } = [Form, Document, Policy, BankDetails, Survey, CheckIn];

    /// <summary>The kinds whose record is looked for: a check-in is held between people, nothing is checked.</summary>
    public static IReadOnlyList<string> Checkable { get; } = [Form, Document, Policy, BankDetails, Survey];

    /// <summary>The kinds that must name a form code, a document type code or a policy code.</summary>
    public static IReadOnlyList<string> NeedsReference { get; } = [Form, Document, Policy, Survey];
}

/// <summary>Error titles of checklists (localization keys, <c>Checklists/Localization/checklists.*.json</c>).</summary>
public static class ChecklistErrors
{
    public const string CompanyRequired = "errors.hrm.checklists.company_required";
    public const string KindInvalid = "errors.hrm.checklists.kind_invalid";
    public const string CodeRequired = "errors.hrm.checklists.code_required";
    public const string CodeTaken = "errors.hrm.checklists.code_taken";
    public const string NameRequired = "errors.hrm.checklists.name_required";
    public const string RuleInvalid = "errors.hrm.checklists.rule_invalid";

    /// <summary>S1.73b (ONB-02, ONB-10): an item's action is not one of the kinds, or names no form, document type or policy where it must.</summary>
    public const string ActionKindInvalid = "errors.hrm.checklists.action_kind_invalid";

    public const string ActionRefRequired = "errors.hrm.checklists.action_ref_required";

    /// <summary>S1.71c review M1 (R-1753): the form of an offboarding item is the leaver's own exit form.</summary>
    public const string FormOwnerOffboarding = "errors.hrm.checklists.form_owner_offboarding";

    /// <summary>S1.73b: the person cannot close an item whose action is not done yet (HR can waive it with a reason).</summary>
    public const string ActionNotDone = "errors.hrm.checklists.action_not_done";
    public const string ItemsRequired = "errors.hrm.checklists.items_required";
    public const string TooManyItems = "errors.hrm.checklists.too_many_items";
    public const string TitleRequired = "errors.hrm.checklists.title_required";
    public const string OwnerKindInvalid = "errors.hrm.checklists.owner_kind_invalid";
    public const string RoleRequired = "errors.hrm.checklists.role_required";
    public const string RoleUnknown = "errors.hrm.checklists.role_unknown";
    public const string OffsetRange = "errors.hrm.checklists.offset_range";
    public const string ClearanceOnboarding = "errors.hrm.checklists.clearance_onboarding";
    public const string TemplateUnknown = "errors.hrm.checklists.template_unknown";
    public const string TemplateKind = "errors.hrm.checklists.template_kind";
    public const string NoTemplate = "errors.hrm.checklists.no_template";
    public const string AlreadyStarted = "errors.hrm.checklists.already_started";
    public const string EmploymentClosed = "errors.hrm.checklists.employment_closed";
    public const string ChecklistClosed = "errors.hrm.checklists.checklist_closed";
    public const string ItemClosed = "errors.hrm.checklists.item_closed";
    public const string NotYourItem = "errors.hrm.checklists.not_your_item";
    public const string AlreadyClaimed = "errors.hrm.checklists.already_claimed";
    public const string NoteRequired = "errors.hrm.checklists.note_required";
    public const string ReasonRequired = "errors.hrm.checklists.reason_required";
    public const string OwnChecklist = "errors.hrm.checklists.own_checklist";
    public const string NoteTooLong = "errors.hrm.checklists.note_too_long";
    public const string SeparationRequired = "errors.hrm.checklists.separation_required";
}

/// <summary>One item of a template as sent and shown. An item sent with the id of an existing item changes it; one without an id is new; an existing item left out is dropped (kept out of new checklists when checklists already refer to it). <paramref name="Title"/> has "en" and may have "ur".</summary>
public sealed record TemplateItemWrite(Guid? Id, int? Seq, IReadOnlyDictionary<string, string>? Title, string? OwnerKind, Guid? OwnerRoleId, int DueOffsetDays, bool IsClearance, string? ActionKind = null, string? ActionRef = null);

/// <summary>A template to create (the company is required) or replace (items are replaced as a set). <paramref name="AppliesRule"/> is a policy assignment rule (empty conditions: everyone).</summary>
public sealed record TemplateWrite(Guid? CompanyId, string? Code, IReadOnlyDictionary<string, string>? Name, string? Kind, JsonElement AppliesRule, int? Seq, IReadOnlyList<TemplateItemWrite>? Items, long? RowVersion);

public sealed record TemplateItemView(Guid Id, int Seq, IReadOnlyDictionary<string, string> Title, string OwnerKind, Guid? OwnerRoleId, string? OwnerRoleCode, int DueOffsetDays, bool IsClearance, string? ActionKind = null, string? ActionRef = null);

public sealed record TemplateView(
    Guid Id, Guid CompanyId, string Code, IReadOnlyDictionary<string, string> Name, string Kind, JsonElement AppliesRule, int? Seq, bool IsActive, long RowVersion, IReadOnlyList<TemplateItemView>? Items, int ItemCount);

/// <summary>Starts a checklist for an employment; no template means the first one whose rule matches.</summary>
public sealed record ChecklistStart(string? Kind, Guid? TemplateId, DateOnly? AnchorDate);

/// <summary>A decision on one item: a note (required for "not applicable"), a reason (required to waive) and the version the caller saw.</summary>
public sealed record TaskDecision(string? Note, long? RowVersion);

/// <summary>One item as the owner or HR sees it.</summary>
public sealed record TaskView(
    Guid Id, Guid ChecklistId, Guid EmploymentId, string EmployeeNo, string Kind, int Seq, IReadOnlyDictionary<string, string> Title, string OwnerKind, Guid? OwnerUserId,
    bool Unclaimed, bool Mine, DateOnly DueDate, bool IsClearance, string Status, bool Overdue, string? Notes, DateTimeOffset? CompletedAt, long RowVersion, string? ActionKind = null, string? ActionRef = null, bool? ActionDone = null);

public sealed record ChecklistProgress(int Total, int Closed, int Overdue);

public sealed record ChecklistView(
    Guid Id, Guid CompanyId, Guid EmploymentId, string EmployeeNo, string Kind, string Status, Guid TemplateId, string TemplateCode, DateOnly? AnchorDate, Guid? SeparationId,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, ChecklistProgress Progress, long RowVersion, IReadOnlyList<TaskView>? Items);

public sealed record ChecklistPage(IReadOnlyList<ChecklistView> Items, int Total);

public sealed record TaskPage(IReadOnlyList<TaskView> Items, int Total);

/// <summary>The query of the checklist overview (HR) and of the task list.</summary>
public sealed record ChecklistQuery(string? Kind, string? Status, Guid? EmploymentId, int Page, int PageSize);

public sealed record TaskQuery(bool Mine, string? Status, Guid? ChecklistId, Guid? EmploymentId, bool? Overdue, int Page, int PageSize);
