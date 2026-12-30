using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payments;

/// <summary>The pure payment rules of slice S1.40a: the split of net pay (FR-HRM-PAY-24), the checks before a bank file (FR-HRM-PAY-23), the reply reader (FR-HRM-PAY-25) and the references (FR-XM-06).</summary>
public sealed class PaymentRulesUnitTests
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private const string GoodIban = "PK36SCBL0000001123456702";

    /// <summary>An IBAN with correct check digits for the country and account part (ISO 13616 mod 97).</summary>
    private static string IbanOf(string country, string bban)
    {
        var digits = string.Concat((bban + country + "00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return $"{country}{98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97):00}{bban}";
    }

    [Fact]
    public void FR_HRM_PAY_24_a_percent_and_a_remainder_add_up_to_the_net_exactly_with_the_rounding_in_the_remainder()
    {
        var plan = PaymentSplitRules.Plan(1_000.01m, 2, [new SplitAccount(A, 1, "percent", 60m), new SplitAccount(B, 2, "remainder", null)]);
        Assert.Null(plan.Problem);
        Assert.Equal([600.01m, 400m], plan.Lines.Select(l => l.Amount));
        Assert.Equal(1_000.01m, plan.Total);
        Assert.Equal(["percent", "remainder"], plan.Lines.Select(l => l.Note));
    }

    [Fact]
    public void FR_HRM_PAY_24_an_amount_split_takes_its_amount_and_the_remainder_the_rest_and_an_amount_above_the_net_is_capped()
    {
        var plan = PaymentSplitRules.Plan(72_500m, 2, [new SplitAccount(B, 2, "remainder", null), new SplitAccount(A, 1, "amount", 10_000m)]);
        Assert.Equal([10_000m, 62_500m], plan.Lines.Select(l => l.Amount));
        var capped = PaymentSplitRules.Plan(5_000m, 2, [new SplitAccount(A, 1, "amount", 10_000m), new SplitAccount(B, 2, "remainder", null)]);
        Assert.Single(capped.Lines); // the whole net goes to the fixed amount's account, the remainder account gets nothing and no empty line is made
        Assert.Equal(5_000m, capped.Lines[0].Amount);
        Assert.Equal("capped", capped.Lines[0].Note);
    }

    [Fact]
    public void FR_HRM_PAY_24_nothing_is_made_without_a_net_or_a_complete_instruction()
    {
        Assert.Equal(PaymentSplitRules.NoPayableNet, PaymentSplitRules.Plan(0m, 2, [new SplitAccount(A, 1, "remainder", null)]).Problem);
        Assert.Equal(PaymentSplitRules.NoPayableNet, PaymentSplitRules.Plan(-5m, 2, [new SplitAccount(A, 1, "remainder", null)]).Problem);
        Assert.Equal(PaymentSplitRules.NoInstruction, PaymentSplitRules.Plan(100m, 2, []).Problem);
        Assert.Equal(PaymentSplitRules.NoRemainderAccount, PaymentSplitRules.Plan(100m, 2, [new SplitAccount(A, 1, "percent", 100m)]).Problem);
    }

    private static PaymentLineFacts Line(int no, decimal amount = 100m, string? iban = GoodIban, string? number = "123456", Guid? result = null, Guid? account = null, string? reference = null, Guid? bank = null) =>
        new(no, result ?? Guid.NewGuid(), amount, "bank_transfer", bank ?? A, iban, number, reference ?? "B/" + no, account ?? Guid.NewGuid());

    [Fact]
    public void FR_HRM_PAY_23_every_rule_has_a_failing_case()
    {
        var needs = new PaymentTemplateNeeds(true, true, true);
        Assert.Contains(PaymentChecks.NoLines, PaymentChecks.Lines([], needs, 0m).Select(f => f.Code));
        Assert.Contains(PaymentChecks.AmountNotPositive, PaymentChecks.Lines([Line(1, 0m)], needs, 0m).Select(f => f.Code));
        Assert.Contains(PaymentChecks.AmountNotPositive, PaymentChecks.Lines([Line(1, -1m), Line(2, 101m)], needs, 100m).Select(f => f.Code));
        Assert.Contains(PaymentChecks.IbanMissing, PaymentChecks.Lines([Line(1, iban: null)], needs, 100m).Select(f => f.Code));
        Assert.Contains(PaymentChecks.IbanInvalid, PaymentChecks.Lines([Line(1, iban: "PK00SCBL0000001123456702")], needs, 100m).Select(f => f.Code));
        Assert.Contains(PaymentChecks.AccountMissing, PaymentChecks.Lines([Line(1, number: " ")], needs, 100m).Select(f => f.Code));
        Assert.Contains(PaymentChecks.BankMissing, PaymentChecks.Lines([new PaymentLineFacts(1, Guid.NewGuid(), 100m, "bank_transfer", null, GoodIban, "1", "B/1", Guid.NewGuid())], needs, 100m).Select(f => f.Code));
        var result = Guid.NewGuid();
        var account = Guid.NewGuid();
        Assert.Contains(PaymentChecks.DuplicateLine, PaymentChecks.Lines([Line(1, result: result, account: account), Line(2, result: result, account: account)], needs, 200m).Select(f => f.Code));
        Assert.Contains(PaymentChecks.DuplicateReference, PaymentChecks.Lines([Line(1, reference: "R"), Line(2, reference: "R")], needs, 200m).Select(f => f.Code));
        Assert.Contains(PaymentChecks.TotalMismatch, PaymentChecks.Lines([Line(1)], needs, 99m).Select(f => f.Code));
        Assert.Equal([new PaymentFinding(PaymentChecks.AccountEnded, 1, false)], PaymentChecks.Lines([Line(1) with { AccountEnded = true }], needs, 100m)); // G4, R-3717: only a warning
        Assert.Equal(PaymentChecks.RunTotalMismatch, PaymentChecks.RunTotal(1_000m, 900m)?.Code);
        Assert.Null(PaymentChecks.RunTotal(1_000m, 1_000m));
    }

    [Fact]
    public void FR_HRM_PAY_23_a_clean_batch_passes_a_shared_account_is_only_a_warning_and_cheque_lines_need_no_account()
    {
        var needs = new PaymentTemplateNeeds(true, false, false);
        Assert.Empty(PaymentChecks.Lines([Line(1), Line(2, iban: IbanOf("PK", "SCBL0000001123456703"), number: "654321")], needs, 200m));
        var shared = PaymentChecks.Lines([Line(1), Line(2)], needs, 200m);
        Assert.All(shared, f => Assert.False(f.Blocking));
        Assert.Equal(2, shared.Count(f => f.Code == PaymentChecks.SharedAccount));
        var cheque = new PaymentLineFacts(1, Guid.NewGuid(), 50m, "cheque", null, null, null, "C/1", null);
        Assert.Empty(PaymentChecks.Lines([cheque], needs, 50m));
    }

    [Fact]
    public void G23_B91_FR_HRM_PAY_23_a_layout_that_prints_whichever_account_there_is_is_content_with_either_never_with_neither()
    {
        var either = new PaymentTemplateNeeds(false, false, false, true, true);
        string[] Codes(string? iban, string? number, PaymentTemplateNeeds needs) => [.. PaymentChecks.Lines([Line(1, iban: iban, number: number)], needs, 100m).Select(f => f.Code)];
        Assert.Empty(Codes(GoodIban, null, either));
        Assert.Empty(Codes(null, "123456", either));
        Assert.Empty(Codes(GoodIban, "123456", either));
        Assert.Equal([PaymentChecks.AccountMissing], Codes(null, " ", either));
        Assert.Equal([PaymentChecks.IbanInvalid], Codes("PK00SCBL0000001123456702", "123456", either)); // what is printed is checked

        // A layout that prints only the IBAN if there is one says nothing of somebody who has a number only: the file would not say where the money goes.
        Assert.Equal([PaymentChecks.AccountMissing], Codes(null, "123456", new PaymentTemplateNeeds(false, false, false, true)));
        Assert.Equal([PaymentChecks.AccountMissing], Codes(GoodIban, null, new PaymentTemplateNeeds(false, false, false, false, true)));

        // A bank that wants both still gets both; one finding each, never two for the same thing.
        Assert.Equal([PaymentChecks.AccountMissing], Codes(GoodIban, null, new PaymentTemplateNeeds(true, true, false)));
        Assert.Equal([PaymentChecks.AccountMissing, PaymentChecks.IbanMissing], Codes(null, null, new PaymentTemplateNeeds(true, true, false)).Order(StringComparer.Ordinal));
        Assert.Equal([PaymentChecks.IbanMissing], Codes(null, "1", new PaymentTemplateNeeds(true, false, false, false, true)));
    }

    [Fact]
    public void G23_B93_FR_HRM_PAY_25_the_same_account_is_the_same_however_it_is_written_and_any_correction_makes_it_another()
    {
        var was = new PaymentTarget("bank_transfer", A, GoodIban, null, "Asma Khan");
        Assert.True(PaymentTargets.Same(was, was with { Iban = "pk36 SCBL 0000 0011 2345 6702", Title = " asma  khan " }));
        Assert.False(PaymentTargets.Same(was, was with { Title = "Asma Bibi" })); // banks refuse a wrong name too
        Assert.False(PaymentTargets.Same(was, was with { BankId = B }));
        Assert.False(PaymentTargets.Same(was, was with { Iban = IbanOf("PK", "SCBL0000001123456703") }));
        Assert.False(PaymentTargets.Same(was, was with { AccountNumber = "0001" }));
        Assert.False(PaymentTargets.Same(was, new PaymentTarget("cash", null, null, null, null)));
    }

    [Fact]
    public void G23_B94_FR_XM_32_the_maker_of_a_batch_confirms_its_payments_only_when_nobody_else_can_and_the_date_lies_between_the_download_and_today()
    {
        Assert.Equal(PaymentConfirmations.Yes, PaymentConfirmations.Decide(A, B, false));
        Assert.Equal(PaymentConfirmations.SomebodyElse, PaymentConfirmations.Decide(A, A, true));
        Assert.Equal(PaymentConfirmations.Alone, PaymentConfirmations.Decide(A, A, false));
        var sent = new DateOnly(2026, 12, 28);
        var today = new DateOnly(2026, 12, 30);
        Assert.Equal([false, true, true, true, false], Enumerable.Range(27, 4).Select(d => new DateOnly(2026, 12, d)).Append(new DateOnly(2026, 12, 31)).Select(d => PaymentConfirmations.DateFits(d, sent, today)));
    }

    [Fact]
    public void FR_HRM_PAY_25_the_reply_reader_maps_columns_by_data_and_returns_rows_it_cannot_read_instead_of_guessing()
    {
        var (rows, error) = PaymentReplyReader.Read("reference,status,bank_reference,reason,date\nB/1,paid,K1,,2026-01-05\nB/2,FAILED,,Closed account,\n,paid,,,\nB/4,maybe,,,\nB/5,paid,,,05-01-2026\n", ReplyMapping.Example);
        Assert.Null(error);
        Assert.Equal(["paid", "failed", "paid", null, "paid"], rows.Select(r => r.Status));
        Assert.Equal(new DateOnly(2026, 1, 5), rows[0].ValueDate);
        Assert.Equal("Closed account", rows[1].Reason);
        Assert.Equal([null, null, PaymentReplyReader.MissingReference, PaymentReplyReader.UnknownStatus, PaymentReplyReader.BadDate], rows.Select(r => r.Problem));

        // Another layout (a bank's own columns and words) is only different data.
        var other = new ReplyMapping(";", true, "Ref", "Result", ["OK", "00"], ["REJ"], null, "Why", null, null);
        var (second, _) = PaymentReplyReader.Read("Ref;Result;Why\nB/1;00;\nB/2;REJ;\"No; account\"\n", other);
        Assert.Equal(["paid", "failed"], second.Select(r => r.Status));
        Assert.Equal("No; account", second[1].Reason);
        Assert.Equal(PaymentReplyReader.BadColumns, PaymentReplyReader.Read("a,b\n1,2\n", ReplyMapping.Example).Error);
    }

    [Fact]
    public void FR_XM_06_a_reference_and_a_batch_number_come_from_the_run_the_mode_and_a_count()
    {
        Assert.Equal("PR-202611-01-B2", PaymentReferences.BatchNo("PR-202611-01", "bank_transfer", 2));
        Assert.Equal("PR-202611-01-Q1", PaymentReferences.BatchNo("PR-202611-01", "cheque", 1));
        Assert.Equal("PR-202611-01-B2/0007", PaymentReferences.Of("PR-202611-01-B2", 7));
    }

    [Fact]
    public void S140a_the_payment_permissions_are_declared_once_and_sensitive()
    {
        Assert.Equal(PaymentPermissions.HandWritten.Count, PaymentPermissions.HandWritten.Distinct(StringComparer.Ordinal).Count());
        var declared = System.Text.Json.JsonDocument.Parse(File.ReadAllText(FindRepoFile("src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/permissions.json"))).RootElement.GetProperty("permissions")
            .EnumerateArray().Where(p => PaymentPermissions.HandWritten.Contains(p.GetProperty("code").GetString()!)).ToList();
        Assert.Equal(PaymentPermissions.HandWritten.Count, declared.Count);
        Assert.All(declared, p => Assert.True(p.GetProperty("sensitive").GetBoolean()));
    }

    private static string FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(relative);
    }
}
