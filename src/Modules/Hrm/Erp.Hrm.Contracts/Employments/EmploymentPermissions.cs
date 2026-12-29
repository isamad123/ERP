namespace Erp.Hrm.Contracts.Employments;

/// <summary>
/// Permissions of the employment services (slice S1.20b, CR-076). The generated writes of <c>hrm.employments</c>,
/// <c>hrm.employment_assignments</c> and <c>hrm.employment_events</c> are closed (ruling Q1, R-113), so their actions are declared by
/// hand in <c>Erp.Hrm.Infrastructure/Access/permissions.json</c>. Reads stay the generated <c>&lt;table&gt;.read</c>.
/// </summary>
public static class EmploymentPermissions
{
    public const string EmploymentsRead = "hrm.employments.read";

    /// <summary>Hire: a new employment (with its first assignment and hire event) for an existing or a new person (FR-HRM-EMP-07).</summary>
    public const string EmploymentsCreate = "hrm.employments.create";

    /// <summary>Type an employee number instead of the next one of the series (FR-HRM-EMP-04, S1.08 ruling Q9). Sensitive.</summary>
    public const string NumberOverride = "hrm.employments.number_override";

    /// <summary>Link an employment to a kernel user or unlink it (FR-HRM-EMP-17): the user then sees the employee's own records. Sensitive.</summary>
    public const string UserLink = "hrm.employments.link_user";

    public const string AssignmentsRead = "hrm.employment_assignments.read";

    public const string EventsRead = "hrm.employment_events.read";

    /// <summary>Record a change of an employment as a dated event with a reason (FR-HRM-EMP-03), corrections included.</summary>
    public const string EventsCreate = "hrm.employment_events.create";

    /// <summary>
    /// Transfer to another company of the customer (FR-XM-30, slice S1.20c): ends the employment and starts a linked one there. The
    /// caller needs the transfer scope on the employment and the create scope in the receiving company.
    /// </summary>
    public const string Transfer = "hrm.employments.transfer";

    public const string ContractsRead = "hrm.contracts.read";

    /// <summary>Record a contract of an employment or renew one as a new linked contract (FR-HRM-EMP-09, slice S1.20c).</summary>
    public const string ContractsCreate = "hrm.contracts.create";

    public const string ProbationRead = "hrm.probation_records.read";

    /// <summary>Extend a probation, record it as not confirmed, or confirm it (with <see cref="EventsCreate"/>; FR-HRM-EMP-10, slice S1.20c).</summary>
    public const string ProbationUpdate = "hrm.probation_records.update";

    public const string BankAccountsRead = "hrm.employee_bank_accounts.read";

    /// <summary>Add a payment account (FR-HRM-EMP-06, slice S1.20d; generated with the field view of the encrypted columns).</summary>
    public const string BankAccountsCreate = "hrm.employee_bank_accounts.create";

    /// <summary>Change or end a payment account (slice S1.20d).</summary>
    public const string BankAccountsUpdate = "hrm.employee_bank_accounts.update";

    /// <summary>Remove a payment account that no payment used (slice S1.20d).</summary>
    public const string BankAccountsDelete = "hrm.employee_bank_accounts.delete";

    /// <summary>See a payment account's full number and IBAN, access-logged (GHR-02, slice S1.20d). Sensitive.</summary>
    public const string BankAccountsReveal = "hrm.employee_bank_accounts.reveal";

    /// <summary>Approve or reject a held change of payment accounts made by someone else (FR-HRM-EMP-06, FR-XM-32, slice S1.20d). Sensitive.</summary>
    public const string BankAccountsApprove = "hrm.employee_bank_accounts.approve";

    public const string RegistrationsRead = "hrm.employment_statutory_registrations.read";

    /// <summary>Record a statutory registration (slice S1.20d; generated with the field view of the encrypted column).</summary>
    public const string RegistrationsCreate = "hrm.employment_statutory_registrations.create";

    public const string RegistrationsUpdate = "hrm.employment_statutory_registrations.update";

    /// <summary>Remove a registration entered by mistake (slice S1.20d).</summary>
    public const string RegistrationsDelete = "hrm.employment_statutory_registrations.delete";

    /// <summary>See a full registration number, access-logged (GHR-02, slice S1.20d). Sensitive.</summary>
    public const string RegistrationsReveal = "hrm.employment_statutory_registrations.reveal";

    /// <summary>Ask to make another of a person's current employments the main one (FR-HRM-EMP-13, slice S1.73a).</summary>
    public const string PrimaryChange = "hrm.employments.primary_change";

    /// <summary>Approve somebody else's change of a person's main employment (FR-HRM-EMP-13, FR-XM-32). Sensitive.</summary>
    public const string PrimaryApprove = "hrm.employments.primary_approve";

    /// <summary>Make, submit and cancel a bulk update of one job field across a selected set of employees (FR-HRM-EMP-12, slice S1.73a).</summary>
    public const string BulkUpdatesCreate = "hrm.bulk_updates.create";

    /// <summary>Apply an approved bulk update and roll an applied one back (FR-HRM-EMP-12): each change is an employment event the caller may write. Sensitive.</summary>
    public const string BulkUpdatesApply = "hrm.bulk_updates.apply";

    /// <summary>Read ID cards (generated read permission of <c>hrm.id_cards</c>, FR-HRM-EMP-14).</summary>
    public const string IdCardsRead = "hrm.id_cards.read";

    /// <summary>Issue or replace an ID card for an employee in scope (FR-HRM-EMP-14, slice S1.73a).</summary>
    public const string IdCardsCreate = "hrm.id_cards.create";

    /// <summary>Mark an ID card lost or revoke it (FR-HRM-EMP-14, slice S1.73a).</summary>
    public const string IdCardsUpdate = "hrm.id_cards.update";

    /// <summary>Every code declared in permissions.json for the employment services (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [EmploymentsCreate, NumberOverride, UserLink, EventsCreate, Transfer, ContractsCreate, ProbationUpdate,
        BankAccountsDelete, BankAccountsReveal, BankAccountsApprove, RegistrationsDelete, RegistrationsReveal, IdCardsCreate, IdCardsUpdate, PrimaryChange, PrimaryApprove, BulkUpdatesCreate, BulkUpdatesApply];
}

/// <summary>The HR events of employments in <c>hrm.outbox_messages</c> (slice S1.20 Build item 9, spec 06a section 30.1). Ids only.</summary>
public static class EmploymentEvents
{
    /// <summary>An employment was created by a hire: {employmentId, personId, companyId, eventId, joiningDate, status}.</summary>
    public const string EmployeeHired = "hrm.employee_hired";

    /// <summary>A person's main employment changed (slice S1.73a, FR-HRM-EMP-13; ids only): {employmentId, personId, companyId, fromEmploymentId}.</summary>
    public const string PrimaryChanged = "hrm.employment.primary_changed";

    /// <summary>An employee asked for a change of their own payment accounts, which waits for a second person (G4; ids and the employee number only): {request_id, employment_id, company_id, employee_no, requested_by}.</summary>
    public const string OwnBankAccountRequested = "hrm.bank_account.change_requested";

    /// <summary>An ID card was issued (slice S1.73a, FR-HRM-EMP-14; ids only): {cardId, employmentId, companyId}.</summary>
    public const string IdCardIssued = "hrm.id_card.issued";

    /// <summary>An ID card stopped being in force (replaced, lost or revoked; ids and the status only): {cardId, employmentId, companyId, status}.</summary>
    public const string IdCardEnded = "hrm.id_card.ended";

    /// <summary>
    /// A change took effect (once per event, on its effective date; ruling Q12): {employmentId, personId, companyId, eventId, kind,
    /// effectiveDate, earliestDate}. <c>earliestDate</c> is the first day whose results may change (a correction that moves a date
    /// back starts there): attendance, leave and payroll recalculate from it (GHR-04, FR-XM-26).
    /// </summary>
    public const string EmployeeChanged = "hrm.employee_changed";

    /// <summary>
    /// An employment ended, once, when its <c>separation</c> event takes effect: {employmentId, personId, companyId, eventId, reasonCode,
    /// separationDate (the last day), nextEmploymentId (the linked employment of a transfer, else null)}. Raised by transfers between
    /// companies (S1.20c) and by the separations of S1.25.
    /// </summary>
    public const string EmployeeSeparated = "hrm.employee_separated";

    /// <summary>A contract's end is near (renewal reminder, FR-HRM-EMP-09): snake_case payload for the notification catalogue.</summary>
    public const string ContractEnding = "hrm.contract_ending";

    /// <summary>A probation's end is near (reminder to the manager and HR, FR-HRM-EMP-10): snake_case payload for the notification catalogue.</summary>
    public const string ProbationEnding = "hrm.probation_ending";

    public const string AggregateType = "hrm.employment";
}
