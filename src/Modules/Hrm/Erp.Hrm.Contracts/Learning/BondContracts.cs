namespace Erp.Hrm.Contracts.Learning;

/// <summary>Permissions of training bonds (slice S1.50b Build item 7; FR-HRM-LND-06). The generated writes of <c>hrm.training_bonds</c> stay closed; the bond service writes.</summary>
public static class BondPermissions
{
    /// <summary>Enter a bond for a person inside the data scope. Sensitive (a person's debt).</summary>
    public const string Manage = "hrm.training_bonds.manage";

    /// <summary>Ask for a bond to be waived with a reason; the waiver waits for approval and is never one's own (FR-XM-32). Sensitive.</summary>
    public const string Waive = "hrm.training_bonds.waive";

    /// <summary>Read bonds and what leaving now would recover (generated permission; amounts also need the salary class).</summary>
    public const string Read = "hrm.training_bonds.read";

    /// <summary>The hand-written codes (declared in permissions.json; kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Manage, Waive];
}

/// <summary>The approval route of a bond waiver and the settlement line kind of a bond (slice S1.50b item 7).</summary>
public static class BondWaiverFlow
{
    /// <summary>The approval of a waiver (CR-105 Q6): the document is the bond.</summary>
    public const string DocumentType = "hrm.bond_waiver";

    /// <summary>The code of the settlement calculator and the line kind (S1.43).</summary>
    public const string SettlementCode = "bond_recovery";
}
