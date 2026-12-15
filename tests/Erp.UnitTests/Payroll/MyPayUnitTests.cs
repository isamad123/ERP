using System.Text.Json;
using Erp.Hrm.Application.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>The pure rules of the phone's own-pay read (slice S1.68d, R-1210, R-1213; FR-HRM-MOB-80, MD-27).</summary>
public sealed class MyPayUnitTests
{
    [Theory]
    [InlineData("earning", false, "earnings")]
    [InlineData("deduction", false, "deductions")]
    [InlineData("employer_contribution", false, null)]
    [InlineData("employer_contribution", true, "employer")]
    [InlineData("reimbursement", false, "others")]
    [InlineData("informational", true, "others")]
    [InlineData("something_new", true, null)]
    [Trait("Requirement", "FR-HRM-MOB-80")]
    public void FR_HRM_MOB_80_a_payslip_line_is_grouped_as_the_payslip_pdf_groups_it_and_the_employers_part_only_where_the_company_prints_it(string kind, bool showEmployer, string? section) =>
        Assert.Equal(section, MyPayRules.Section(kind, showEmployer));

    [Theory]
    [InlineData("0", 60, 0)]
    [InlineData("15", 60, 15)]
    [InlineData("600", 60, 60)]
    [InlineData("-5", 600, 0)]
    [InlineData("null", 600, 0)]
    [InlineData("\"30\"", 600, 0)]
    [Trait("Requirement", "FR-HRM-MOB-81")]
    public void FR_HRM_MOB_81_MD_27_a_phone_setting_that_is_missing_or_unreadable_is_zero_meaning_never_and_never_above_its_range(string json, int max, int expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, MyPayRules.Whole(doc.RootElement, max));
    }
}
