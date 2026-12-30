namespace Erp.Hrm.Contracts.Payroll;

/// <summary>
/// Permissions of the income tax services of slice S1.36b (CR-109 S1.36b detail): the employee's own declarations (<see cref="Declare"/>), their verification line by line by
/// someone else (<see cref="Verify"/>, FR-XM-32; also the decide permission of document type <c>hrm.tax_declaration</c>), previous-employer income (create, update and delete
/// keep the codes the generated writes had; held for a second person with <c>hrm.pay.change.approve</c> while <c>hrm.pay.change_approval</c> is on), adding a statutory table
/// version (<see cref="TablesCreate"/>, held the same way) and the read-only preview of a new table or rule version (<see cref="Preview"/>). Amounts also need the salary field class (GHR-06).
/// </summary>
public static class TaxPermissions
{
    public const string Declare = "hrm.tax_declarations.declare";
    public const string Verify = "hrm.pay.tax.verify";
    public const string Preview = "hrm.pay.tax.preview";
    public const string DeclarationsRead = "hrm.tax_declarations.read";
    public const string PreviousRead = "hrm.previous_employer_income.read";
    public const string PreviousCreate = "hrm.previous_employer_income.create";
    public const string PreviousUpdate = "hrm.previous_employer_income.update";
    public const string PreviousDelete = "hrm.previous_employer_income.delete";
    public const string TablesRead = "hrm.statutory_tables.read";
    public const string TablesCreate = "hrm.statutory_tables.create";

    /// <summary>Every code declared in permissions.json for the tax services (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Declare, Verify, Preview, PreviousCreate, PreviousUpdate, PreviousDelete, TablesCreate];
}

/// <summary>Names of the income tax services of slice S1.36b.</summary>
public static class TaxNames
{
    /// <summary>The approval document type of a tax declaration (route: payroll officer, then payroll manager as fallback; the employee is the subject and never decides).</summary>
    public const string DeclarationDocumentType = "hrm.tax_declaration";

    /// <summary>File owner of declaration proofs (owner id: the declaration).</summary>
    public const string DeclarationOwnerType = "hrm.tax_declarations";

    /// <summary>File owner of previous-employer certificates (owner id: the employment).</summary>
    public const string PreviousOwnerType = "hrm.previous_employer_income";

    /// <summary>Held change of previous-employer income (a second person while <c>hrm.pay.change_approval</c> is on).</summary>
    public const string PreviousChangeKind = "hrm.previous_employer_income.change";

    /// <summary>Held new statutory table version (a second person while <c>hrm.pay.change_approval</c> is on).</summary>
    public const string TableVersionKind = "hrm.statutory_table.version";

    /// <summary>Held correction of a table version from its first day (G7, R-3764): always a second person.</summary>
    public const string TableCorrectionKind = "hrm.statutory_table.correct";

    /// <summary>The pack object type of a statutory table version (R-405): key <c>&lt;code&gt;/&lt;yyyy-MM-dd&gt;</c>.</summary>
    public const string TablePackObjectType = "statutory_table";
}
