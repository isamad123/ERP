using System.Text.Json;
using Erp.Hrm.Application.Expenses;
using Erp.Hrm.Application.Payroll;

namespace Erp.UnitTests.Expenses;

/// <summary>What a claim still pays, the statement file, the checks of a travel request and the journal facts (slice S1.75d, FR-HRM-EXP-04, FR-HRM-EXP-08, R-2051, R-2052, R-2058, R-2059).</summary>
public sealed class ClaimPayableUnitTests
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly DateOnly Day = new(2026, 12, 10);

    [Theory]
    [InlineData(1200, 0, 1000, 1000, 200)] // the claim is more than the advance: the excess is paid
    [InlineData(700, 0, 1000, 700, 0)] // less: 300 of the advance stays open
    [InlineData(1200, 500, 1000, 700, 0)] // the company paid 500 to the card issuer first
    [InlineData(1200, 1200, 1000, 0, 0)]
    [InlineData(1200, 0, 0, 0, 1200)]
    public void FR_HRM_EXP_04_FR_HRM_EXP_08_a_claim_pays_what_neither_the_company_card_nor_the_advance_covered(int approved, int card, int open, int applied, int payable)
    {
        Assert.Equal(applied, ClaimPayableRules.AdvanceToApply(approved, card, open));
        Assert.Equal(payable, ClaimPayableRules.Payable(approved, card, applied));
    }

    [Fact]
    public void FR_HRM_EXP_05_the_split_by_component_adds_up_to_what_is_payable_and_never_changes()
    {
        PayableLine[] lines = [new(B, 300.25m, false), new(A, 100m, false), new(A, 50m, true), new(B, 0m, false)];
        var split = ClaimPayableRules.ByComponent(lines, 150m);
        Assert.Equal(new Dictionary<Guid, decimal> { [B] = 250.25m }, split); // A (100) is used up first, then 50 of B
        Assert.Equal(ClaimPayableRules.Payable(450.25m, ClaimPayableRules.CompanyPaid(lines), 150m), split.Values.Sum());
        Assert.Equal(split, ClaimPayableRules.ByComponent(lines.Reverse(), 150m));
        Assert.Empty(ClaimPayableRules.ByComponent(lines, 400.25m));
    }

    private static CardFileResult Read(string date, string amount, string format = "dd/MM/yyyy") =>
        CardFileRules.Read(["Date", "Amount", "Currency"], [(2, [date, amount, "pkr"])], new CardFileColumns("date", "Amount", "Currency", null, null), format);

    [Theory]
    [InlineData("1,234.50", "1234.50")]
    [InlineData("1,23,456", "123456")] // grouped as in Pakistan
    [InlineData("-99.9", "-99.9")]
    [InlineData("0012", "12")]
    public void FR_HRM_EXP_08_an_amount_in_the_file_is_read_exactly(string text, string expected)
    {
        var line = Assert.Single(Read("03/04/2026", text).Lines);
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), line.Amount);
        Assert.Equal(new DateOnly(2026, 4, 3), line.Date); // the format chosen decides, not a guess
        Assert.Equal("PKR", line.CurrencyCode);
    }

    [Theory]
    [InlineData("12,50")] // a decimal comma is never read as 1250
    [InlineData("1.234,50")]
    [InlineData("1,2345")]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("12 PKR")]
    [InlineData("1e3")]
    public void FR_HRM_EXP_08_an_amount_that_is_not_certain_is_a_problem_with_its_row_never_a_number(string text)
    {
        var read = Read("03/04/2026", text);
        Assert.Empty(read.Lines);
        Assert.Equal(new CardFileProblem(2, "amount", CardFileRules.AmountUnreadable), Assert.Single(read.Problems));
    }

    [Fact]
    public void FR_HRM_EXP_08_the_date_format_and_the_columns_are_the_persons_choice()
    {
        Assert.Equal(CardFileRules.DateUnreadable, Assert.Single(Read("2026-04-03", "5").Problems).Key);
        Assert.Contains("dateFormat", Read("03/04/2026", "5", "d/M/yy").FieldErrors.Keys);
        var wrong = CardFileRules.Read(["Date"], [], new CardFileColumns("Date", "Total", "Curr", null, null), "yyyy-MM-dd");
        Assert.Equal(["columns.amount", "columns.currency"], wrong.FieldErrors.Keys.Order());
        Assert.Equal(new CardFileColumns("Transaction Date", null, "Currency", "Description", null), CardFileRules.Suggest(["Transaction Date", "Currency", "Description", "Total"]));
    }

    private static TravelRequestInput Trip(decimal? estimate = 500m, decimal? advance = 200m, DateOnly? leg = null, string mode = "air") =>
        new(null, "Visit", Day, Day.AddDays(2), estimate, advance, [new TravelLegInput("Lahore", "Karachi", leg ?? Day, mode, null)], null);

    [Fact]
    public void FR_HRM_EXP_04_a_request_needs_an_itinerary_inside_the_trip_an_estimate_and_an_advance_within_it()
    {
        Assert.Empty(TravelRules.Check(Trip()));
        Assert.Empty(TravelRules.Check(Trip(advance: null)));
        Assert.Equal([TravelRules.LegOutside], TravelRules.Check(Trip(leg: Day.AddDays(3)))["legs[0].travelOn"]);
        Assert.Equal([TravelRules.ModeInvalid], TravelRules.Check(Trip(mode: "camel"))["legs[0].mode"]);
        Assert.Equal([TravelRules.AdvanceAboveEstimate], TravelRules.Check(Trip(advance: 501m))["advanceRequested"]);
        Assert.Equal([TravelRules.AmountInvalid], TravelRules.Check(Trip(advance: 0m))["advanceRequested"]);
        Assert.Equal([TravelRules.Required], TravelRules.Check(Trip(estimate: null, advance: null))["estimatedCost"]);
        Assert.Equal([TravelRules.Required], TravelRules.Check(Trip() with { Legs = [] })["legs"]);
        Assert.Equal([TravelRules.DatesOrder], TravelRules.Check(Trip() with { EndDate = Day.AddDays(-1) })["endDate"]);
    }

    [Theory]
    [InlineData("paid", "travel_advance_paid", 1000)]
    [InlineData("applied", "travel_advance_applied", 700)]
    [InlineData("returned", "travel_advance_returned", 300)]
    [InlineData("written_off", "travel_advance_written_off", 90)]
    [InlineData(null, "company_card", -50)] // an undone card match
    public void FR_HRM_EXP_06_an_offset_is_one_expense_fact_with_a_key_of_its_own(string? kind, string key, int amount)
    {
        var id = Guid.CreateVersion7();
        var payload = JsonSerializer.SerializeToElement(new { companyId = A, currencyCode = "PKR", kind, amount, date = "2026-12-10", requestNo = "TR-2026-00001" });
        var draft = JournalFactRules.FromExpenseOffset(payload, id, "hrm.travel_advance.recorded");
        var fact = Assert.Single(draft!.Facts);
        Assert.Equal((JournalFactRules.KindExpense, key, (decimal)amount), (fact.Kind, fact.Key, fact.Amount));
        Assert.Equal((id, Day, "PKR"), (draft.SourceId, draft.Date, draft.Currency));
        Assert.Null(JournalFactRules.FromExpenseOffset(JsonSerializer.SerializeToElement(new { companyId = A, currencyCode = "PKR", kind = "other", amount = 1, date = "2026-12-10" }), id, "x"));
    }

    [Fact]
    public void FR_HRM_EXP_04_every_reason_of_a_refusal_has_an_English_and_an_Urdu_text()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Erp.sln")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        string[] keys = [.. TravelRules.Keys, CardMatchRules.PaidByRequired, CardMatchRules.ClaimFinished, CardMatchRules.OwnCard, CardMatchRules.ClaimLineTaken, CardFileRules.ColumnMissing, CardFileRules.DateFormatRequired, CardFileRules.DateUnreadable, CardFileRules.AmountUnreadable];
        foreach (var language in new[] { "en", "ur" })
        {
            using var texts = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Expenses/Localization", $"expenses.{language}.json")));
            Assert.All(keys, k => Assert.False(string.IsNullOrWhiteSpace(texts.RootElement.GetProperty(k).GetString()), k));
        }
    }

    [Fact]
    public void FR_HRM_LON_06_only_the_facts_report_reads_the_benchmark_setting_so_no_pay_run_can_use_it()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Erp.sln")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var readers = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".g.cs", StringComparison.Ordinal) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f) is var text && (text.Contains("HrmLoanBenchmarkTable", StringComparison.Ordinal) || text.Contains("hrm.loan.benchmark_table", StringComparison.Ordinal)))
            .Select(Path.GetFileName);
        Assert.Equal(["LoanReportService.cs"], readers); // R-2054: inactive until a payroll and tax professional gives the method
    }
}
