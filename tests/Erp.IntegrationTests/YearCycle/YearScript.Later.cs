namespace Erp.IntegrationTests.YearCycle;

/// <summary>
/// The place for scenarios that are not in the simulation yet (R-2121): the work is not in <c>main</c>, or it is and its story is still to be written. To add one: put its story in <c>Stories()</c> in <c>YearScript.cs</c>, what the
/// book expects of it to <c>YearBook</c>, what people do to <c>YearSimulation</c>, and take the line out here. Until then the report prints every line as not covered.
/// </summary>
internal sealed partial class YearScript
{
    public static IReadOnlyList<(string What, string WaitsFor)> Later { get; } =
    [
        ("Early salary release: part of the salary paid before the month's payroll and netted by it (payments, journal and the bank file of both)", "CR-201, pull request #392; its story comes in a later pull request"),
        ("One payroll for several companies, pay in a second currency, and a loan that moves with a person to another company", "pull request #394; its story comes in a later pull request, with the monthly tie-out report S1.83c"),
        ("Travel advances settled by a claim, and company card statements", "in the product since pull request #387; its story comes in a later pull request, with S1.83c"),
    ];

    /// <summary>What the suite does not look at by design, with where it is tested instead.</summary>
    public static IReadOnlyList<string> NotCovered { get; } =
    [
        "Any real tax, contribution or labour rule: every number here is invented. The Pakistan pack has its own tests and needs the professional's validation.",
        "The payslip document and its e-mail (payslip tests), and what a bank does with its file.",
        "A loan settled early: the book follows the product, which takes nothing in the running month's payroll and the rest in the next. Whether that is right is an open question (R-2127).",
        "Leave at the year's end when December was locked before the leave year was closed (the second case of ruling R-2147): the simulation closes the leave year first. And two small points left open by the payroll fixes S1.83b: a certificate held back for somebody with two jobs in one month (L6), and the money set aside for leave no policy decided on (L7).",
        "The leave entries of unpaid leave: check 4 looks at annual and casual leave only. What unpaid days take off the pay is checked on every payslip.",
        "Weekly pay, several currencies and employees who move between pay groups.",
        "Real customer data: that is the parallel run against the old payroll.",
    ];
}
