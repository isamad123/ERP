namespace Erp.IntegrationTests.YearCycle;

/// <summary>
/// The place for scenarios that are not in the simulation yet (R-2121): the work is not in <c>main</c>, or it is and its story is still to be written. To add one: put its story in <c>Stories()</c> in <c>YearScript.cs</c>, what the
/// book expects of it to <c>YearBook</c>, what people do to <c>YearSimulation</c>, and take the line out here. Until then the report prints every line as not covered.
/// </summary>
internal sealed partial class YearScript
{
    public static IReadOnlyList<(string What, string WaitsFor)> Later { get; } =
    [
        ("Early salary release: part of the salary paid before the month's payroll and netted by it (payments, journal and the bank file of both)", "CR-201, pull request #392: the story, its expected figures and its actions are written and tried on that branch (YearScript.Early.cs), and join when it is merged (R-2377)"),
        ("The tie-out page of the product itself, for payroll and finance on real data (FR-KRN-QAS-02); the tables in this report are the simulation's own", "a slice of its own, with a permission, an export and both languages (R-2370)"),
    ];

    /// <summary>What the suite does not look at by design, with where it is tested instead.</summary>
    public static IReadOnlyList<string> NotCovered { get; } =
    [
        "Any real tax, contribution or labour rule: every number here is invented. The Pakistan pack has its own tests and needs the professional's validation.",
        "The payslip document and its e-mail (payslip tests), and what a bank does with its file.",
        "A loan settled early: the book follows the product, which takes nothing in the running month's payroll and the rest in the next. Whether that is right is an open question (R-2127).",
        "Leave at the year's end when December was locked before the leave year was closed (the second case of ruling R-2147): the simulation closes the leave year first. And two small cases corrected since by S1.83d with tests of their own: the certificate of somebody with two jobs in one month (L6), and the money set aside for leave no policy decided on (L7).",
        "The leave entries of unpaid leave: check 4 looks at annual and casual leave only. What unpaid days take off the pay is checked on every payslip.",
        "Weekly pay, and employees who move between pay groups of one company or change the currency their pay is agreed in (R-2185, tested on its own).",
        "A move to another company in the middle of a month, a move entered late, and a person who works in both companies at once: the simulated move is on the first of a month and entered before it (R-2372).",
        "The payroll professional's answers on pay in another currency: it counts for no tax and no contribution here, because the product leaves such a person's payslip incomplete otherwise (R-2066).",
        "What becomes of the provident fund of somebody who moves to another company: the person who moves pays into no fund. The specification names service, leave and loans only, and the product has no step for a fund balance (question to the coordinator, R-2443).",
        "Leave in the tie-out tables: they compare money. Leave is compared day by day with the independent book (check 4); the tie-out page of the product is to show the leave movement too (FR-KRN-QAS-02).",
        "Much happening in the second company: it has the person who moved and one colleague with the same pay all year, so no raise, leave request, reopened payroll, claim or final settlement there.",
        "Leave paid out at the year's end to somebody paid in another currency: that person's leave is arranged so that nothing would be paid out, because there is no rule for it.",
        "A card statement that comes after a travel advance has already covered the whole claim: the product lists the purchase as too late; no story tells it.",
        "Real customer data: that is the parallel run against the old payroll.",
    ];
}
