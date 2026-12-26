using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payslips;

/// <summary>The pure rules of payslips and the payroll reports (slice S1.40b): the password rules, the year-to-date sums and every report's totals (FR-HRM-PAY-28, FR-HRM-PAY-29).</summary>
public sealed class PayslipUnitTests
{
    [Theory]
    [InlineData("35202-1234567-9", 4, 1990, "56791990")]
    [InlineData("3520212345679", 4, 1985, "56791985")]
    [InlineData("35202-1234567-9", 6, 2001, "345679" + "2001")]
    public void FR_HRM_PAY_28_the_id_and_birth_year_rule_takes_the_last_digits_then_the_year(string id, int digits, int year, string expected) =>
        Assert.Equal(expected, PayslipRules.IdDigitsBirthYear(id, digits, year));

    [Theory]
    [InlineData(null, 4, 1990)]
    [InlineData("", 4, 1990)]
    [InlineData("123", 4, 1990)] // fewer digits than the rule needs: nothing is guessed
    [InlineData("35202-1234567-9", 4, null)]
    [InlineData("35202-1234567-9", 4, 1800)]
    [InlineData("35202-1234567-9", 0, 1990)]
    public void FR_HRM_PAY_28_the_id_and_birth_year_rule_gives_nothing_when_the_record_lacks_what_it_needs(string? id, int digits, int? year) =>
        Assert.Null(PayslipRules.IdDigitsBirthYear(id, digits, year));

    [Theory]
    [InlineData("alpha-alpha-alpha-1", 8, null)]
    [InlineData("short", 8, "errors.hrm.payslip.password_too_short")]
    [InlineData(" padded-secret ", 8, "errors.hrm.payslip.password_invalid")]
    [InlineData("tab\there-secret", 8, "errors.hrm.payslip.password_invalid")]
    [InlineData("", 8, "errors.hrm.payslip.password_invalid")]
    public void FR_HRM_PAY_28_a_slip_password_the_employee_chooses_is_checked(string password, int minimum, string? problem) =>
        Assert.Equal(problem, PayslipRules.CheckChosen(password, minimum));

    [Fact]
    public void FR_HRM_PAY_28_a_password_longer_than_the_limit_is_refused() =>
        Assert.Equal(PayslipErrors.PasswordInvalid, PayslipRules.CheckChosen(new string('a', PayslipRules.MaxPasswordLength + 1), 8));

    [Fact]
    public void FR_HRM_PAY_28_year_to_date_adds_the_results_up_to_the_slip_and_takes_the_tax_figures_of_the_latest()
    {
        var results = new List<YtdResult>
        {
            new(new DateOnly(2026, 7, 1), 100m, 10m, 90m, 5m, 100m, 3m, null, At(7)),
            new(new DateOnly(2026, 8, 1), 110m, 12m, 98m, 6m, 210m, 7m, null, At(8)),
            new(new DateOnly(2026, 9, 1), 120m, 14m, 106m, 7m, 330m, 12m, null, At(9)),
        };
        var august = PayslipRules.Ytd(results, new DateOnly(2026, 8, 1));
        Assert.Equal(new YearToDate(210m, 22m, 188m, 11m, 210m, 7m, 2), august); // September is not counted in August's slip
        var september = PayslipRules.Ytd(results, new DateOnly(2026, 9, 1));
        Assert.Equal(330m, september.Gross);
        Assert.Equal(12m, september.TaxYtd);
        Assert.Equal(3, september.Periods);
        Assert.Equal(new YearToDate(0m, 0m, 0m, 0m, 0m, 0m, 0), PayslipRules.Ytd([], new DateOnly(2026, 8, 1)));
    }

    /// <summary>When a run of the month was worked out: its 25th, and <paramref name="hours"/> later.</summary>
    private static DateTimeOffset At(int month, int hours = 0) => new(2026, month, 25, 9 + hours, 0, 0, TimeSpan.Zero);

    /// <summary>S1.83b (R-2149): with a regular and an off-cycle run in the latest month, the year to date is that of the result whose run was locked last, in whatever order the rows come and whichever was worked out last.</summary>
    [Fact]
    public void FR_HRM_PAY_28_S183b_with_two_results_in_the_latest_month_the_tax_to_date_is_that_of_the_one_locked_last()
    {
        YtdResult july = new(new DateOnly(2026, 7, 1), 1000m, 10m, 990m, 0m, 1000m, 10m, At(7, 5), At(7));
        YtdResult first = new(new DateOnly(2026, 8, 1), 500m, 50m, 450m, 0m, 0m, 0m, At(8, 4), At(8, 3)); // an untaxed run: worked out last, locked first
        YtdResult last = new(new DateOnly(2026, 8, 1), 1000m, 10m, 990m, 0m, 2500m, 70m, At(8, 5), At(8));
        foreach (var results in new[] { new[] { july, first, last }, [last, first, july], [first, last, july] })
        {
            Assert.Equal(new YearToDate(2500m, 70m, 2430m, 0m, 2500m, 70m, 3), PayslipRules.Ytd(results, new DateOnly(2026, 8, 1)));
        }
    }

    private static readonly ReportResult A = new(Guid.Parse("00000000-0000-0000-0000-00000000000a"), Guid.CreateVersion7(), "E-1", "Amina Khan", Guid.Parse("00000000-0000-0000-0000-0000000000d1"), 2026, 30m, 1000m, 100m, 900m, 120m, 1000m, 40m, 10m);
    private static readonly ReportResult B = new(Guid.Parse("00000000-0000-0000-0000-00000000000b"), Guid.CreateVersion7(), "E-2", "Bilal Shah", Guid.Parse("00000000-0000-0000-0000-0000000000d2"), 2026, 28m, 800m, 50m, 750m, 90m, 800m, 20m, 20m);

    private static ReportLine Line(ReportResult r, string code, string kind, decimal amount, bool statutory = false, string allocation = "{}") =>
        new(r.ResultId, Guid.Parse("00000000-0000-0000-0000-0000000000" + (code == "BASIC" ? "c1" : code == "TAX" ? "c2" : "c3")), code, code + " name", kind, statutory, statutory ? "regular" : null, amount, allocation);

    [Fact]
    public void FR_HRM_PAY_29_the_register_and_the_employer_cost_add_up_to_the_results()
    {
        var register = PayrollReportRules.Register([A, B], PayrollReportRules.TotalsOf([A, B]), u => u?.ToString()[^2..]);
        Assert.Equal(2, register.Rows.Count);
        Assert.Equal(1800m, register.Totals["gross"]);
        Assert.Equal(1650m, register.Totals["net"]);
        Assert.Equal(210m, register.Totals["employerCost"]);
        Assert.Equal("E-1", register.Rows[0]["employeeNo"]);
        List<ReportLine> employer = [Line(A, "EOBI", "employer_contribution", 50m), Line(B, "EOBI", "employer_contribution", 30m)];
        var cost = PayrollReportRules.EmployerCost([A, B], PayrollReportRules.TotalsOf([A, B], employer), PayrollReportRules.EmployerOf(employer));
        Assert.Equal(80m, cost.Totals["employerContributions"]);
        Assert.Equal(210m, cost.Totals["employerCost"]);
    }

    [Fact]
    public void FR_HRM_PAY_29_the_component_and_statutory_summaries_group_by_component_and_statutory_flag()
    {
        var lines = new List<ReportLine>
        {
            Line(A, "BASIC", "earning", 1000m), Line(B, "BASIC", "earning", 800m), Line(A, "TAX", "deduction", 90m, statutory: true), Line(B, "TAX", "deduction", 40m, statutory: true), Line(A, "FUND", "deduction", 10m),
        };
        var summary = PayrollReportRules.ComponentSummary(PayrollReportRules.SumsOf(lines));
        Assert.Equal(3, summary.Rows.Count);
        Assert.Equal(1800m, summary.Totals["earning"]);
        Assert.Equal(140m, summary.Totals["deduction"]);
        var statutory = PayrollReportRules.StatutorySummary(PayrollReportRules.SumsOf(lines));
        Assert.Single(statutory.Rows);
        Assert.Equal(130m, statutory.Rows[0]["amount"]);
        Assert.Equal(2, statutory.Rows[0]["employees"]);
        Assert.Equal("regular", statutory.Rows[0]["taxTreatment"]);
    }

    [Fact]
    public void FR_HRM_PAY_29_the_tax_summary_shows_the_stored_figures_and_the_difference_to_the_previous_period()
    {
        var tax = PayrollReportRules.TaxSummary([A, B], PayrollReportRules.TotalsOf([A, B]));
        Assert.Equal(60m, tax.Totals["taxYtd"]);
        Assert.Equal(1800m, tax.Totals["taxableIncomeYtd"]);
        Assert.Equal(30m, tax.Totals["taxThisPeriod"]); // A: 40 - 10, B: 20 - 20
        Assert.Equal(30m, tax.Rows[0]["taxThisPeriod"]);
        Assert.Equal(0m, tax.Rows[1]["taxThisPeriod"]);
    }

    [Fact]
    public void FR_HRM_PAY_29_costing_splits_each_line_by_its_allocation_and_the_parts_equal_the_total()
    {
        var unit1 = Guid.Parse("00000000-0000-0000-0000-0000000000d1");
        var unit2 = Guid.Parse("00000000-0000-0000-0000-0000000000d2");
        var split = $$"""{"orgUnitId":"{{unit1}}","split":[{"department":"{{unit1}}","pct":0.6},{"department":"{{unit2}}","pct":0.4}]}""";
        var lines = new List<ReportLine> { Line(A, "BASIC", "earning", 1000m, allocation: split), Line(A, "EOBI", "employer_contribution", 50m, allocation: split), Line(A, "TAX", "deduction", 90m, allocation: split) };
        var costing = PayrollReportRules.Costing(lines, byCostCentre: false, id => id?.ToString()[^2..]);
        Assert.Equal(1050m, costing.Totals["total"]);
        Assert.Equal(1000m, costing.Totals["earnings"]);
        Assert.Equal(50m, costing.Totals["employerContributions"]);
        Assert.Equal(2, costing.Rows.Count);
        Assert.Equal(1050m, costing.Rows.Sum(r => (decimal)r["total"]!)); // a deduction is not a cost: left out
    }

    [Fact]
    public void FR_HRM_PAY_29_the_headcount_reconciliation_counts_every_state_and_lists_who_has_no_result()
    {
        var people = new List<ReportRunEmployee>
        {
            new(A.EmploymentId, "E-1", "calculated", true, []), new(B.EmploymentId, "E-2", "calculated", true, []), new(Guid.CreateVersion7(), "E-3", "excluded", false, ["accepted:negative_net"]), new(Guid.CreateVersion7(), "E-4", "held", false, []),
        };
        var headcount = PayrollReportRules.Headcount(people, PayrollReportRules.HeadcountOf(people, [A, B]));
        Assert.Equal(4, headcount.Totals["inRun"]);
        Assert.Equal(2, headcount.Totals["withResult"]);
        Assert.Equal(2, headcount.Totals["withoutResult"]);
        Assert.Equal(2, headcount.Totals["paid"]);
        Assert.Equal(1, headcount.Totals["status_excluded"]);
        Assert.Equal("E-3", headcount.Rows[0]["employeeNo"]);
    }

    [Fact]
    public void FR_HRM_PAY_29_every_report_code_has_columns_and_only_amounts_are_salary_class()
    {
        foreach (var code in PayrollReportCodes.All)
        {
            var columns = PayrollReportRules.ColumnsOf(code);
            Assert.NotNull(columns);
            Assert.NotEmpty(columns);
            Assert.All(columns, c => Assert.True(c.FieldClass is null or "salary"));
            Assert.Equal("hrm.rpt_pay_" + code, PayrollReportCodes.ExportType(code));
        }

        Assert.Null(PayrollReportRules.ColumnsOf("nonsense"));
        List<ReportPayment> payments = [new ReportPayment(A.ResultId, "B-1", 1, "B-1/1", "E-1", "Amina", "****1234", "Bank", "bank_transfer", "pending", 900m), new ReportPayment(B.ResultId, "B-2", 1, "B-2/1", "E-2", "Bilal", null, null, "cheque", "pending", 750m)];
        var bank = PayrollReportRules.BankAdvice(payments, PayrollReportRules.PaymentsOf(payments));
        Assert.Equal(1650m, bank.Totals["amount"]);
        Assert.Equal(900m, bank.Totals["bank_transfer"]);
        Assert.Equal(750m, bank.Totals["cheque"]);
    }
}
