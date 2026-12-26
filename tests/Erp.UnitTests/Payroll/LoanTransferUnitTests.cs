using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>What happens to a loan when its borrower moves to another company of the group (slice S1.75b, FR-XM-30, R-2067, R-2068), the journal facts of the move, and the texts.</summary>
public sealed class LoanTransferUnitTests
{
    private static readonly LoanTransferFacts Ready = new("active", Settle: false, PayrollDone: true, RequestOpen: false, Balance: 60_000m, OpenPrincipal: 60_000m, OpenInstallments: 2, Currency: "XTA",
        FromFrequency: "monthly", TypeFound: true, ToCurrency: "XTA", ToFrequency: "monthly", FreePeriods: 12);

    [Fact]
    public void FR_XM_30_a_loan_moves_only_when_nothing_would_have_to_be_guessed_and_otherwise_the_first_reason_is_named()
    {
        Assert.Equal(LoanTransferStates.Due, LoanTransferRules.Decide(Ready));
        Assert.Equal(LoanTransferStates.Moved, LoanTransferRules.Decide(Ready with { LoanStatus = "transferred" }));
        Assert.Equal(LoanTransferStates.NotPaidOut, LoanTransferRules.Decide(Ready with { LoanStatus = "approved" }));
        Assert.Equal(LoanTransferStates.Left, LoanTransferRules.Decide(Ready with { Settle = true, PayrollDone = false }));
        Assert.Equal(LoanTransferStates.WaitingPayroll, LoanTransferRules.Decide(Ready with { PayrollDone = false, TypeFound = false }));
        Assert.Equal(LoanTransferStates.WaitingRequest, LoanTransferRules.Decide(Ready with { RequestOpen = true }));
        Assert.Equal(LoanTransferStates.ScheduleDiffers, LoanTransferRules.Decide(Ready with { OpenPrincipal = 59_999.99m }));
        Assert.Equal(LoanTransferStates.ScheduleDiffers, LoanTransferRules.Decide(Ready with { Balance = 0m, OpenPrincipal = 0m }));
        Assert.Equal(LoanTransferStates.NoPayGroup, LoanTransferRules.Decide(Ready with { ToCurrency = null, ToFrequency = null }));
        Assert.Equal(LoanTransferStates.CurrencyDiffers, LoanTransferRules.Decide(Ready with { ToCurrency = "XTB" })); // a loan is never converted
        Assert.Equal(LoanTransferStates.FrequencyDiffers, LoanTransferRules.Decide(Ready with { ToFrequency = "weekly" })); // four times as fast is not "the same terms"
        Assert.Equal(LoanTransferStates.NeedsType, LoanTransferRules.Decide(Ready with { TypeFound = false }));
        Assert.Equal(LoanTransferStates.CalendarShort, LoanTransferRules.Decide(Ready with { FreePeriods = 1 }));
    }

    [Fact]
    public void S175b_review_M2_FR_XM_30_payroll_is_told_only_of_a_loan_a_person_has_to_act_on_and_every_state_has_a_text_on_the_screen()
    {
        Assert.Equal([LoanTransferStates.Moved, LoanTransferStates.Due, LoanTransferStates.WaitingPayroll, LoanTransferStates.WaitingRequest], LoanTransferStates.All.Where(s => !LoanTransferRules.NeedsPerson(s)));
        var folder = Path.Combine(RepositoryRoot.Find(AppContext.BaseDirectory), "web/packages/i18n/messages");
        foreach (var language in new[] { "en", "ur" })
        {
            var texts = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, $"loans.{language}.json")))!;
            Assert.All(LoanTransferStates.All, s => Assert.True(texts.ContainsKey("loan.move.state." + s), s));
        }
    }

    [Fact]
    public void FR_HRM_LON_07_FR_XM_27_each_company_gets_its_own_side_of_the_move()
    {
        var company = Guid.CreateVersion7();
        JournalEventDraft Draft(string direction) => JournalFactRules.FromLoanTransferred(JsonSerializer.SerializeToElement(new
        {
            loanId = Guid.CreateVersion7(), loanNo = "LN-1", companyId = company, direction, amount = 60_000m, currencyCode = "XTA", txnDate = "2027-02-01",
        }), Guid.CreateVersion7())!;
        var (left, came) = (Draft("out"), Draft("in"));
        Assert.Equal((company, "XTA", new DateOnly(2027, 2, 1)), (left.CompanyId, left.Currency, left.Date));
        Assert.Equal((JournalFactRules.KindLoan, JournalFactRules.LoanTransferOut, 60_000m), (left.Facts[0].Kind, left.Facts[0].Key, left.Facts[0].Amount));
        Assert.Equal((JournalFactRules.LoanTransferIn, 60_000m), (came.Facts[0].Key, came.Facts[0].Amount));
        Assert.Null(JournalFactRules.FromLoanTransferred(JsonSerializer.SerializeToElement(new { companyId = company, direction = "sideways", txnDate = "2027-02-01", currencyCode = "XTA" }), company));
    }

    [Fact]
    public void FR_HRM_PAY_37_every_refusal_of_a_rate_and_of_a_loan_move_has_an_English_and_an_Urdu_text_and_a_rate_must_fit_exactly()
    {
        var folder = Path.Combine(RepositoryRoot.Find(AppContext.BaseDirectory), "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        foreach (var (file, keys) in new[] { ("pay", PayPeriodRateRules.Keys), ("loans", LoanTransferRules.Keys) })
        {
            var en = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, file + ".en.json")))!;
            var ur = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(folder, file + ".ur.json")))!;
            Assert.All(keys, k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k) && en[k] != ur[k], k));
        }

        Assert.True(PayPeriodRateRules.RateFits(278.1234567891m));
        Assert.False(PayPeriodRateRules.RateFits(278.12345678912m));
        Assert.False(PayPeriodRateRules.RateFits(0m));
        Assert.False(PayPeriodRateRules.RateFits(1_000_000_000m));
    }
}
