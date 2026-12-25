namespace Erp.IntegrationTests.YearCycle;

/// <summary>
/// The place for scenarios that wait for work that is not in <c>main</c> yet (R-2121). When one of these is merged: add its story to <c>Stories()</c> in <c>YearScript.cs</c>, what the
/// book expects of it to <c>YearBook</c>, what people do to <c>YearSimulation</c>, and take the line out here. Until then the report prints every line as not covered.
/// </summary>
internal sealed partial class YearScript
{
    public static IReadOnlyList<(string What, string WaitsFor)> Later { get; } =
    [
        ("Early salary release: part of the salary paid before the month's payroll and netted by it (payments, journal and the bank file of both)", "CR-201, pull request #392"),
        ("One payroll for several companies: each company's journal, bank file and loans stay its own", "pull request #394"),
        ("Travel advances settled by a claim, and the new expense functions", "pull request #387"),
    ];

    /// <summary>What the suite does not look at by design, with where it is tested instead.</summary>
    public static IReadOnlyList<string> NotCovered { get; } =
    [
        "Any real tax, contribution or labour rule: every number here is invented. The Pakistan pack has its own tests and needs the professional's validation.",
        "The payslip document and its e-mail (payslip tests), and what a bank does with its file.",
        "Weekly pay, several currencies and employees who move between pay groups.",
        "Real customer data: that is the parallel run against the old payroll.",
    ];
}
