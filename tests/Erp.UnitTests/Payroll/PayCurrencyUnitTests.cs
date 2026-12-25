using System.Text;
using System.Text.Json;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// Pay agreed in another currency (slice S1.75b, FR-HRM-PAY-37; R-2064 to R-2066, R-2057) as pure rules, with fictional currencies (XTA, XTB) and rates: each expected value is
/// worked out here by hand. A snapshot without another currency keeps its bytes; money of a statutory base is never converted.
/// </summary>
public sealed class PayCurrencyUnitTests
{
    private static readonly DateOnly Start = new(2027, 1, 1);
    private static readonly DateOnly End = new(2027, 1, 31);
    private static readonly Guid Structure = Guid.CreateVersion7();
    private static readonly SnapshotRate Rate = new(Guid.CreateVersion7(), "XTB", 2.5m, new DateOnly(2027, 1, 25));

    [Fact]
    public void FR_HRM_PAY_37_recurring_pay_is_worked_out_in_its_own_currency_and_converted_at_the_frozen_rate()
    {
        // 1,000.00 XTB basic; 10% of it; a formula with a number of its own currency: 1,000 + 100 + (1,000 x 0.05 + 7) = 1,157 XTB = 2,892.50 XTA.
        var b = new Snap("XTB") { Rates = [Rate] };
        var basic = b.Add("BASIC", "fixed", amount: 1_000m);
        b.Add("HOUSE", "percent_of", percent: 10m, bases: [basic]);
        b.Add("FUEL", "formula", formula: "BASIC * 0.05 + 7");
        b.Add("CANTEEN", "fixed", amount: 33.333m, kind: "deduction"); // 83.3325 -> 83.33
        var calc = PayEngine.Calculate(b.Build(), []);
        Assert.True(calc.Complete, Problems(calc));
        Assert.Equal(2_500m, Of(calc, "BASIC"));
        Assert.Equal(250m, Of(calc, "HOUSE"));
        Assert.Equal(142.50m, Of(calc, "FUEL"));
        Assert.Equal(83.33m, Of(calc, "CANTEEN"));
        Assert.Equal(2_892.50m, calc.Gross);
        Assert.Equal(2_809.17m, calc.Net);
        var step = Assert.Single(calc.Trace, t => t.Component == "BASIC" && t.Step == "conversion");
        Assert.Contains("XTB 1000 x 2.5 (2027-01-25", step.Text, StringComparison.Ordinal);
        Assert.Contains(Rate.RateId.ToString(), step.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void FR_HRM_PAY_37_a_joiner_a_rate_per_day_and_a_change_of_currency_inside_the_period()
    {
        // Joined on the 17th: 15 of 31 days of 3,100 XTB x 2.5 = 7,750 -> 3,750.
        var joiner = new Snap("XTB") { Rates = [Rate], Employed = new DateRange(new DateOnly(2027, 1, 17), End) };
        joiner.Add("BASIC", "fixed", amount: 3_100m, rule: "calendar_days");
        joiner.Add("MEAL", "per_day", amount: 4m); // 15 days x 4 XTB = 60 XTB = 150 XTA; the line shows the converted rate
        var calc = PayEngine.Calculate(joiner.Build(), []);
        Assert.True(calc.Complete, Problems(calc));
        Assert.Equal(3_750m, Of(calc, "BASIC"));
        Assert.Equal(150m, Of(calc, "MEAL"));
        Assert.Equal((10m, 15m), (calc.Lines.Single(l => l.Code == "MEAL").Rate, calc.Lines.Single(l => l.Code == "MEAL").Units));

        // 6,200 XTA until the 10th, then 3,100 XTB: 10 days x 200 + 21 days x (7,750 / 31 = 250) = 2,000 + 5,250.
        var change = new Snap("XTA") { Rates = [Rate] };
        change.Add("BASIC", "fixed", amount: 6_200m, rule: "calendar_days");
        change.Revise(new DateOnly(2027, 1, 11), "XTB", 3_100m);
        calc = PayEngine.Calculate(change.Build(), []);
        Assert.True(calc.Complete, Problems(calc));
        Assert.Equal(7_250m, Of(calc, "BASIC"));
    }

    [Fact]
    public void S175b_review_L4_FR_HRM_PAY_37_R_2066_arrears_of_a_month_paid_at_a_rate_are_converted_money_too()
    {
        // Paid in the run's currency now. 500 is still owed for an earlier month that was paid at an exchange rate; the component counts for tax meanwhile.
        PayCalculation Of(bool? converted, bool flagged)
        {
            var b = new Snap("XTA");
            var basic = b.Add("BASIC", "fixed", amount: 1_000m, flags: flagged ? new Dictionary<string, bool> { ["taxable"] = true } : null);
            b.Inputs.Add(new PayInputItem(b.Employment, "retro", "hrm.retro_adjustments", Guid.CreateVersion7()) { ComponentId = basic, Amount = 500m, PeriodStart = Start.AddMonths(-1), Converted = converted });
            return PayEngine.Calculate(b.Build(), []);
        }

        Assert.Contains(Of(true, flagged: true).Problems, p => p.Key == PayEngine.ConvertedStatutory && p.Subject == "BASIC");
        Assert.True(Of(null, flagged: true).Complete); // an ordinary difference is what it always was
        Assert.Equal(1_500m, Of(true, flagged: false).Net);
        Assert.DoesNotContain("converted", JsonSerializer.Serialize(new PayInputItem(Guid.Empty, "retro", "x", null), JsonSerializerOptions.Web), StringComparison.OrdinalIgnoreCase); // and its snapshot keeps its bytes
    }

    [Fact]
    public void FR_HRM_PAY_37_units_paid_at_a_rate_agreed_in_another_currency_are_converted_and_an_amount_entered_for_the_run_is_not()
    {
        var b = new Snap("XTB") { Rates = [Rate] };
        b.Add("BASIC", "fixed", amount: 1_000m);
        var extra = b.Add("EXTRA", "manual", amount: 8m);
        var gift = b.Add("GIFT", "manual");
        b.Inputs.Add(new PayInputItem(b.Employment, "test", "hours", Guid.CreateVersion7()) { ComponentId = extra, Units = 3m }); // 3 x 8 XTB = 24 XTB = 60 XTA
        b.Inputs.Add(new PayInputItem(b.Employment, "test", "gift", Guid.CreateVersion7()) { ComponentId = gift, Amount = 40m }); // entered in the run's currency
        var calc = PayEngine.Calculate(b.Build(), []);
        Assert.True(calc.Complete, Problems(calc));
        Assert.Equal(60m, Of(calc, "EXTRA"));
        Assert.Equal(40m, Of(calc, "GIFT"));

        // An off-cycle run (inputs only) with units and no approved rate: never paid as if 8 XTB were 8 XTA.
        var bonus = PayEngine.Calculate(b.Build() with { Scope = PayMemberScopes.Inputs, Rates = null }, []);
        Assert.False(bonus.Complete);
        Assert.Contains(bonus.Problems, p => p.Key == PayEngine.CurrencyRateMissing && p.Subject == "XTB");
        Assert.DoesNotContain(bonus.Lines, l => l.Code == "EXTRA");
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "test_kind")]
    public void FR_HRM_PAY_37_R_2057_converted_money_of_a_statutory_base_makes_the_employee_incomplete_even_without_a_statutory_component(bool flag, string? label)
    {
        var b = new Snap("XTB") { Rates = [Rate] };
        b.Add("BASIC", "fixed", amount: 1_000m, flags: flag ? new() { ["test_base"] = true } : null, label: label);
        b.Add("FREE", "fixed", amount: 100m);
        var calc = PayEngine.Calculate(b.Build(), []);
        Assert.False(calc.Complete);
        Assert.Equal([new PayProblem(PayEngine.ConvertedStatutory, "BASIC")], calc.Problems);

        // The same pay agreed in the run's currency is worked out as before.
        var own = new Snap("XTA");
        own.Add("BASIC", "fixed", amount: 1_000m, flags: flag ? new() { ["test_base"] = true } : null, label: label);
        Assert.True(PayEngine.Calculate(own.Build(), []).Complete);
    }

    [Fact]
    public void FR_HRM_PAY_37_without_a_rate_for_the_currency_or_with_a_lookup_in_a_table_of_amounts_nothing_is_guessed()
    {
        var b = new Snap("XTC") { Rates = [Rate] }; // the frozen rate is of another currency
        b.Add("BASIC", "fixed", amount: 1_000m);
        Assert.Contains(PayEngine.Calculate(b.Build(), []).Problems, p => p.Key == PayEngine.CurrencyRateMissing && p.Subject == "XTC");

        var t = new Snap("XTB") { Rates = [Rate] };
        t.Add("BASIC", "fixed", amount: 1_000m);
        t.Add("BAND", "table_lookup", table: "test.bands");
        Assert.Contains(PayEngine.Calculate(t.Build(), []).Problems, p => p.Key == PayEngine.ConvertedTable && p.Subject == "BAND");
    }

    [Fact]
    public void FR_HRM_PAY_31_FR_HRM_PAY_37_a_snapshot_without_another_currency_keeps_its_bytes_and_one_with_a_rate_gives_the_same_result_when_read_back()
    {
        var plain = new Snap("XTA");
        plain.Add("BASIC", "fixed", amount: 1_000m);
        Assert.DoesNotContain("rates", Encoding.UTF8.GetString(PaySnapshotCodec.Canonical(plain.Build())), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("S1.54b.1", PayEngine.Version); // nothing calculated before is worked out differently, so the version stays (R-2065)

        var b = new Snap("XTB") { Rates = [Rate] };
        b.Add("BASIC", "fixed", amount: 1_234.5678m, rule: "calendar_days");
        var snapshot = b.Build();
        var canonical = PaySnapshotCodec.Canonical(snapshot);
        var read = PaySnapshotCodec.Read(canonical);
        Assert.Equal(canonical, PaySnapshotCodec.Canonical(read));
        Assert.Equal(PayEngine.Calculate(snapshot, []).Lines, PayEngine.Calculate(read, []).Lines);
        Assert.NotEqual(PaySnapshotCodec.Hash(canonical), PaySnapshotCodec.Hash(PaySnapshotCodec.Canonical(snapshot with { Rates = [Rate with { Rate = 2.6m }] })));

        // A retroactive what-if keeps the period's own rate.
        Assert.Equal(snapshot.Rates, RetroRules.Current(snapshot).Rates);
    }

    [Fact]
    public void FR_HRM_PAY_37_the_rounding_mode_of_the_run_decides_the_converted_amount_too()
    {
        // 1.13 XTB x 2.5 = 2.825: away from zero 2.83, to even 2.82.
        foreach (var (mode, expected) in new[] { (PayRounding.HalfAwayFromZero, 2.83m), (PayRounding.HalfEven, 2.82m) })
        {
            var b = new Snap("XTB") { Rates = [Rate], Mode = mode };
            b.Add("BASIC", "fixed", amount: 1.13m);
            Assert.Equal(expected, Of(PayEngine.Calculate(b.Build(), []), "BASIC"));
        }
    }

    private static decimal Of(PayCalculation calc, string code) => calc.Lines.Single(l => l.Code == code).Amount;

    private static string Problems(PayCalculation calc) => string.Join(", ", calc.Problems.Select(p => p.Key + ":" + p.Subject));

    /// <summary>One employee, January 2027, paid in XTA by a structure agreed in <paramref name="currency"/>.</summary>
    private sealed class Snap(string currency)
    {
        private readonly List<SnapshotComponent> _components = [];
        private readonly List<SnapshotStructureRow> _rows = [];
        private readonly List<SnapshotCompensationLine> _lines = [];
        private (DateOnly From, string Currency, decimal Amount)? _revision;

        public Guid Employment { get; } = Guid.CreateVersion7();

        public IReadOnlyList<SnapshotRate>? Rates { get; init; }

        public string Mode { get; init; } = PayRounding.HalfAwayFromZero;

        public DateRange Employed { get; init; } = new(Start, End);

        public List<PayInputItem> Inputs { get; } = [];

        public Guid Add(string code, string method, decimal? amount = null, decimal? percent = null, Guid[]? bases = null, string? formula = null, string? table = null, string rule = "none",
            string kind = "earning", Dictionary<string, bool>? flags = null, string? label = null)
        {
            var id = Guid.CreateVersion7();
            var order = _components.Count + 1;
            _components.Add(new SnapshotComponent(id, code, kind, order,
                [new SnapshotVersion(Guid.CreateVersion7(), new DateOnly(2026, 1, 1), null, method, formula, bases ?? [], table, rule, null, null, flags ?? [], label)]));
            _rows.Add(new SnapshotStructureRow(Guid.CreateVersion7(), Structure, id, order, null, null, false, currency, new DateOnly(2026, 1, 1), null));
            _lines.Add(new SnapshotCompensationLine(id, amount, percent, null));
            return id;
        }

        /// <summary>From a day of the period, another currency and another amount of the first component.</summary>
        public void Revise(DateOnly from, string to, decimal amount) => _revision = (from, to, amount);

        public PaySnapshot Build()
        {
            var first = new SnapshotCompensation(Guid.CreateVersion7(), Structure, new DateOnly(2026, 1, 1), _revision?.From, currency, _lines);
            List<SnapshotCompensation> compensation = [first];
            if (_revision is { } r)
            {
                compensation.Add(new SnapshotCompensation(Guid.CreateVersion7(), Structure, r.From, null, r.Currency, [.. _lines.Select((l, i) => i == 0 ? l with { Amount = r.Amount } : l)]));
            }

            return new PaySnapshot(PayEngine.Version,
                new SnapshotRun(Guid.CreateVersion7(), "regular", Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 2026, 7, Start, End, "XTA", 2, Mode),
                new SnapshotEmployment(Employment, "permanent", new DateOnly(2026, 1, 1), null, [Employed]),
                [], new SnapshotDays(true, []), compensation, _rows, _components, [], Inputs, [], new Dictionary<string, JsonElement>()) { Rates = Rates };
        }
    }
}
