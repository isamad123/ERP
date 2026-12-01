using System.Text;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Contracts.Itg;

namespace Erp.UnitTests.Payroll;

/// <summary>Slice S1.45 rules without a database: FR-HRM-PAY-30 and FR-XM-27 (facts, mapping, balance, determinism), FR-XM-06 (reversal), file formats as data.</summary>
public sealed class JournalUnitTests
{
    private static readonly DateOnly Day = new(2026, 11, 30);

    private static JournalEventInput Event(string reference, params JournalFact[] facts) => new(Guid.NewGuid(), reference, Day, "PKR", null, facts);

    private static JournalFact Fact(string key, decimal amount, string? allocation = null) => new("pay_component", key, allocation, null, amount, key);

    private static JournalMapping Map(string key, string? allocation = null) => new("pay_component", key, allocation, "D-" + key + allocation, "C-" + key + allocation);

    [Fact]
    public void FR_XM_27_every_fact_becomes_a_debit_and_a_credit_so_the_journal_balances_and_totals_equal_the_facts()
    {
        var build = JournalRules.Build([Event("PAY-1", Fact("BASIC", 100m), Fact("TAX", 12.5m))], [Map("BASIC"), Map("TAX")]);
        Assert.True(build.Complete);
        Assert.True(build.Balanced);
        Assert.Equal(112.5m, build.TotalDebit);
        Assert.Equal(build.TotalDebit, build.TotalCredit);
        Assert.Equal(["D-BASIC", "C-BASIC", "D-TAX", "C-TAX"], build.Lines.Select(l => l.Account));
        Assert.Equal([1, 2, 3, 4], build.Lines.Select(l => l.LineNo));
    }

    [Fact]
    public void FR_XM_27_an_unmapped_fact_is_listed_once_never_guessed_and_the_most_specific_mapping_wins()
    {
        var build = JournalRules.Build([Event("PAY-1", Fact("BASIC", 10m, "CC1"), Fact("BASIC", 5m, "CC2"), Fact("BONUS", 1m), Fact("BONUS", 2m))], [Map("BASIC"), Map("BASIC", "CC1")]);
        Assert.False(build.Complete);
        Assert.Equal([new JournalUnmapped("pay_component", "BONUS", null)], build.Unmapped);
        Assert.Contains(build.Lines, l => l.Account == "D-BASICCC1" && l.Debit == 10m);
        Assert.Contains(build.Lines, l => l.Account == "D-BASIC" && l.Debit == 5m); // CC2 has no mapping of its own: the one for any allocation
        Assert.DoesNotContain(build.Lines, l => l.Memo == "pay_component:BONUS");
    }

    [Fact]
    public void FR_XM_06_a_negative_fact_swaps_the_sides_and_a_reversal_is_the_exact_opposite()
    {
        var original = Event("PAY-1", Fact("BASIC", 100m), Fact("TAX", 12.5m));
        var reversal = original with { Reference = "REV-PAY-1", ReversesReference = "PAY-1", Facts = JournalRules.Negate(original.Facts) };
        var a = JournalRules.Build([original], [Map("BASIC"), Map("TAX")]);
        var b = JournalRules.Build([reversal], [Map("BASIC"), Map("TAX")]);
        Assert.True(b.Balanced);
        for (var i = 0; i < a.Lines.Count; i += 2)
        {
            Assert.Equal(a.Lines[i].Account, b.Lines[i + 1].Account);
            Assert.Equal(a.Lines[i].Debit, b.Lines[i + 1].Credit);
        }

        Assert.All(b.Lines, l => Assert.Equal("PAY-1", l.Reverses));
        Assert.Equal(JournalRules.EventTotal(original.Facts), JournalRules.EventTotal(reversal.Facts));
    }

    [Fact]
    public void FR_XM_27_zero_facts_are_left_out_and_amounts_keep_four_decimals()
    {
        var build = JournalRules.Build([Event("PAY-1", Fact("BASIC", 0m), Fact("TAX", 0.00004m), Fact("OT", 1.23456m))], [Map("OT"), Map("TAX"), Map("BASIC")]);
        Assert.Equal(1.2346m, build.TotalDebit);
        Assert.Equal(2, build.Lines.Count);
    }

    [Fact]
    public void FR_ADM_INT_02_a_format_is_data_and_the_same_lines_always_give_the_same_bytes()
    {
        using var attrs = JsonDocument.Parse("""{"kind":"csv","delimiter":";","dateFormat":"dd/MM/yyyy","columns":[{"header":"Acct","field":"account"},{"header":"Dr","field":"debit"},{"header":"Cr","field":"credit"},{"header":"Date","field":"date"},{"header":"Memo","field":"memo"}]}""");
        var format = JournalFiles.ParseFormat("custom", attrs.RootElement, out var error);
        Assert.Null(error);
        var build = JournalRules.Build([Event("PAY-1", Fact("=BASIC", 100m))], [Map("=BASIC")]);
        var one = JournalFiles.Write(format!, build.Lines);
        Assert.Equal(one, JournalFiles.Write(format!, build.Lines));
        var text = Encoding.UTF8.GetString(one);
        Assert.StartsWith("Acct;Dr;Cr;Date;Memo\r\n", text, StringComparison.Ordinal);
        Assert.Contains("D-=BASIC;100.0000;0.0000;30/11/2026;'=BASIC", text, StringComparison.Ordinal); // text a spreadsheet would run as a formula is neutralised only when it starts with one
        Assert.DoesNotContain(",", text.Split("\r\n")[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"kind":"xml","columns":[{"header":"A","field":"account"}]}""")]
    [InlineData("""{"kind":"csv","columns":[]}""")]
    [InlineData("""{"kind":"csv","columns":[{"header":"A","field":"employee_name"}]}""")]
    [InlineData("""{"kind":"csv","delimiter":"\"","columns":[{"header":"A","field":"account"}]}""")]
    [InlineData("""{"kind":"csv","dateFormat":"%%%%q","columns":[{"header":"A","field":"account"}]}""")]
    public void FR_ADM_INT_01_a_format_that_cannot_be_used_is_refused_with_a_key(string json)
    {
        using var attrs = JsonDocument.Parse(json);
        Assert.Null(JournalFiles.ParseFormat("bad", attrs.RootElement, out var error));
        Assert.Equal("errors.journal.format_invalid", error);
    }

    [Fact]
    public void FR_HRM_PAY_30_the_run_event_has_one_fact_per_component_and_allocation_and_names_no_employee()
    {
        var company = Guid.NewGuid();
        var run = Guid.NewGuid();
        var basic = Guid.NewGuid();
        var tax = Guid.NewGuid();
        var unit = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["pay_run_id"] = run, ["company_id"] = company, ["run_no"] = "R-7", ["period_end"] = "2026-11-30", ["payment_date"] = "2026-12-01", ["currency_code"] = "PKR",
            ["by_component"] = new[] { new Dictionary<string, object?> { ["component_id"] = basic, ["code"] = "BASIC", ["amount"] = 300m }, new Dictionary<string, object?> { ["component_id"] = tax, ["code"] = "TAX", ["amount"] = 30m } },
            ["by_allocation"] = new[]
            {
                new Dictionary<string, object?> { ["component_id"] = basic, ["department_id"] = unit, ["cost_center_ref"] = null, ["project"] = null, ["amount"] = 200m },
                new Dictionary<string, object?> { ["component_id"] = basic, ["department_id"] = null, ["cost_center_ref"] = "CC-9", ["project"] = null, ["amount"] = 100m },
                new Dictionary<string, object?> { ["component_id"] = tax, ["department_id"] = unit, ["cost_center_ref"] = null, ["project"] = null, ["amount"] = 30m },
            },
        });
        using var doc = JsonDocument.Parse(json);
        Assert.Equal([unit], JournalFactRules.DepartmentsOf(doc.RootElement));
        var draft = JournalFactRules.FromRunFinalized(doc.RootElement, new Dictionary<Guid, string> { [unit] = "ENG" }, out var unnamed);
        Assert.Empty(unnamed);
        Assert.NotNull(draft);
        Assert.Equal("PAY-R-7", draft.Reference);
        Assert.Equal(new DateOnly(2026, 11, 30), draft.Date);
        Assert.Equal(run, draft.SourceId);
        Assert.Equal(3, draft.Facts.Count);
        Assert.Contains(draft.Facts, f => f.Key == "BASIC" && f.Allocation == "ENG" && f.Amount == 200m);
        Assert.Contains(draft.Facts, f => f.Key == "BASIC" && f.Allocation == "CC-9" && f.Amount == 100m);
        Assert.Equal(330m, draft.Facts.Sum(f => f.Amount));
    }

    [Fact]
    public void FR_HRM_LON_07_a_recovery_through_a_run_is_not_a_journal_event_but_a_repayment_outside_payroll_is()
    {
        var loan = Guid.NewGuid();
        var company = Guid.NewGuid();
        using var viaRun = JsonDocument.Parse(JsonSerializer.Serialize(new { loanNo = "L1", companyId = company, principalAmount = 10m, interestAmount = 1m, currencyCode = "PKR", payRunId = Guid.NewGuid(), txnDate = "2026-11-30" }));
        Assert.Null(JournalFactRules.FromLoanRecovered(viaRun.RootElement, loan));
        using var outside = JsonDocument.Parse(JsonSerializer.Serialize(new { loanNo = "L1", companyId = company, principalAmount = 10m, interestAmount = 1m, currencyCode = "PKR", payRunId = (Guid?)null, txnDate = "2026-11-30", reference = "R1" }));
        var draft = JournalFactRules.FromLoanRecovered(outside.RootElement, loan);
        Assert.NotNull(draft);
        Assert.Equal(["receipt", "interest"], draft.Facts.Select(f => f.Key));
        Assert.Equal(loan, draft.SourceId);
    }
}
