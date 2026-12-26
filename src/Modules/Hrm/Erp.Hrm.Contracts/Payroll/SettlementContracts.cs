namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// Permissions of the final settlement (slice S1.43, CR-099 and its S1.43 detail; FR-HRM-PAY-26, -27, FR-XM-29). The generated writes of <c>hrm.final_settlements</c>,
/// <c>hrm.final_settlement_lines</c> and <c>hrm.final_settlement_items</c> are closed; the settlement service writes them. Who may see a settlement is the data scope of the
/// grant on <c>hrm.final_settlements</c>; amounts also need the salary field class (GHR-06).
/// </summary>
public static class SettlementPermissions
{
    public const string Read = "hrm.final_settlements.read";

    /// <summary>Open, calculate, add HR's lines and unreturned assets, recover or reassign open items, send for approval, cancel and issue the statement and letter. Sensitive.</summary>
    public const string Manage = "hrm.settlement.manage";

    /// <summary>Ask to write off an open item with a reason (ruling Q2); the write-off waits for approval (document type <c>hrm.settlement_writeoff</c>). Sensitive.</summary>
    public const string WriteOff = "hrm.settlement.writeoff";

    /// <summary>Decide a settlement or a write-off (the decide permission of both document types); never one's own (FR-XM-32). Sensitive.</summary>
    public const string Approve = "hrm.settlement.approve";

    /// <summary>The employee acknowledges their own statement and full-and-final letter (FR-HRM-PAY-27).</summary>
    public const string Acknowledge = "hrm.settlement.acknowledge";

    /// <summary>The hand-written permission codes of this part (declared in <c>permissions.json</c>).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Manage, WriteOff, Approve, Acknowledge];
}

/// <summary>Document types, events, option-list items and the policy type of the final settlement (slice S1.43).</summary>
public static class SettlementEvents
{
    /// <summary>The approval of a settlement (maker-checker, Build item 5).</summary>
    public const string DocumentType = "hrm.final_settlement";

    /// <summary>The approval of a write-off of one open item (ruling Q2; a second step above the threshold setting).</summary>
    public const string WriteOffDocumentType = "hrm.settlement_writeoff";

    public const string AggregateType = "hrm.final_settlement";

    /// <summary>A settlement was approved: {settlement_id, employment_id, company_id, pay_run_id, separation_id, approved_by}; never an amount.</summary>
    public const string Approved = "hrm.settlement.approved";

    /// <summary>A settlement's run was paid: {settlement_id, employment_id, company_id, pay_run_id}; never an amount.</summary>
    public const string Paid = "hrm.settlement.paid";

    /// <summary>The statement and full-and-final letter were issued and wait for the employee's acknowledgement.</summary>
    public const string Issued = "hrm.settlement.issued";

    /// <summary>The policy type that names the components of the settlement lines, the wage and the notice and leave formulas (CR-099 S1.43 detail c).</summary>
    public const string PolicyType = "final_settlement";

    /// <summary>The letter types of the statement and of the full-and-final letter (ruling Q5; items of the option list <c>hrm.letter_types</c>).</summary>
    public const string StatementLetterType = "settlement_statement";

    public const string FinalLetterType = "full_final_letter";

    /// <summary>The setting of the write-off amount from which a second approval step is added (ruling Q2; 0 = never).</summary>
    public const string WriteOffThresholdSetting = "hrm.settlement.writeoff_threshold";

    /// <summary>The source type of the leave payout entries and letters a settlement makes.</summary>
    public const string SourceType = "hrm.final_settlements";
}

/// <summary>Statuses, line kinds, sources and resolutions of a settlement (the data design lists them).</summary>
public static class SettlementStatuses
{
    public const string Draft = "draft";
    public const string Calculated = "calculated";
    public const string Blocked = "blocked";
    public const string Submitted = "submitted";
    public const string Approved = "approved";
    public const string Paid = "paid";
    public const string Cancelled = "cancelled";

    /// <summary>The statuses in which lines and open items may still change.</summary>
    public static IReadOnlyList<string> Drafting { get; } = [Draft, Calculated, Blocked];

    public const string Recovered = "recovered";
    public const string WrittenOff = "written_off";
    public const string Reassigned = "reassigned";

    public static IReadOnlyList<string> Resolutions { get; } = [Recovered, WrittenOff, Reassigned];

    /// <summary>The line kinds HR may add by hand (with a note; ruling Q4 for assets).</summary>
    public static IReadOnlyList<string> ManualKinds { get; } = ["asset_recovery", "bonus", "tax_adjustment", "pf_payout", "other"];

    /// <summary>The line kinds that take money from the leaver (recoveries); the others pay them.</summary>
    public static IReadOnlyList<string> RecoveryKinds { get; } = ["notice_recovery", "loan_recovery", "advance_recovery", "asset_recovery", "bond_recovery", "early_salary_recovery"];
}
