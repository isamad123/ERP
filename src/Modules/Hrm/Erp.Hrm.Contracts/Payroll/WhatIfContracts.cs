namespace Erp.Hrm.Contracts.Payroll;

/// <summary>Permissions of the what-if simulation (slice S1.75a item 1, FR-HRM-PAY-36). A simulation also needs the results scope and the salary field class of the people it shows (GHR-06).</summary>
public static class WhatIfPermissions
{
    /// <summary>Work out the payroll effect of a change set over a run's stored snapshots. Writes nothing; every use is access-logged (sensitive).</summary>
    public const string Simulate = "hrm.pay.simulate";

    /// <summary>Every code declared in permissions.json for the simulation (kept in step by a unit test).</summary>
    public static IReadOnlyList<string> HandWritten { get; } = [Simulate];
}

/// <summary>Names of the what-if simulation (slice S1.75a).</summary>
public static class WhatIfNames
{
    /// <summary>The export type of a simulation's differences (filter <c>{"runId": ..., "changes": [...]}</c>): an optional file, the only place a simulation's result is kept (FR-ADM-DAT-04).</summary>
    public const string ExportType = "hrm.rpt_pay_whatif";
}
