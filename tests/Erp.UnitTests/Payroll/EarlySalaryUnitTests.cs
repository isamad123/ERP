using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The pure rules of early salary release (slice S1.82a; CR-201, R-2096 to R-2102; FR-HRM-PAY-09, -15; FR-XM-27), worked out by hand in the comments. <b>Every number, flag and tax here is FICTIONAL
/// and for tests only</b> (AS-4): TEST_TAX is 10% of the lines flagged <c>test_base</c>.
/// </summary>
[Trait("Requirement", "FR-HRM-PAY-15")]
[Trait("ChangeRequest", "CR-201")]
public sealed class EarlySalaryUnitTests
{
    private static readonly DateOnly Start = new(2027, 4, 1);
    private static readonly DateOnly End = new(2027, 4, 30);
    private static readonly DateOnly Release = new(2027, 4, 20);
    private static readonly Guid ReleaseId = Guid.CreateVersion7();

    /// <summary>A month of 30 days: BASIC 60,000 by calendar days (2,000 a day, flagged test_base), a one-time BONUS (test_base), TEST_TAX, a LOAN deduction, and the two early salary components.</summary>
    private sealed class Month
    {
        public Guid Basic { get; } = Guid.CreateVersion7();

        public Guid Bonus { get; } = Guid.CreateVersion7();

        public Guid Tax { get; } = Guid.CreateVersion7();

        public Guid Loan { get; } = Guid.CreateVersion7();

        public Guid Payment { get; } = Guid.CreateVersion7();

        public Guid Recovery { get; } = Guid.CreateVersion7();

        public List<PayInputItem> Inputs { get; } = [];

        public decimal? CapPercent { get; init; }

        public Dictionary<string, bool> RecoveryFlags { get; init; } = [];

        public SnapshotEarlySalary? Early { get; set; }

        public Month Unpaid(params int[] days)
        {
            Inputs.AddRange(days.Select(d => new PayInputItem(Guid.Empty, "attendance", "hrm.leave_requests", Guid.CreateVersion7(), PayInputNames.UnpaidLeaveDays, 1m, new DateOnly(2027, 4, d))));
            return this;
        }

        public Month Amount(Guid component, decimal amount, string provider = "pay_inputs")
        {
            Inputs.Add(new PayInputItem(Guid.Empty, provider, "test", Guid.CreateVersion7(), ComponentId: component, Amount: amount));
            return this;
        }

        public Month Due(decimal balance, DateOnly? carriedFrom = null, Guid? release = null)
        {
            Inputs.Add(new PayInputItem(Guid.Empty, EarlySalaryRules.Provider, "hrm.early_salary_releases", release ?? Guid.CreateVersion7(), ComponentId: Recovery, Amount: balance, PeriodStart: carriedFrom));
            return this;
        }

        public Month ReleaseOf(decimal? share, decimal? cap = null)
        {
            Early = new SnapshotEarlySalary(ReleaseId, Release, Release.AddDays(1), [.. Enumerable.Range(21, 10).Select(d => new DateOnly(2027, 4, d))], share, cap, Payment);
            return this;
        }

        public PaySnapshot Build(string engine = PayEngine.Version)
        {
            var structure = Guid.CreateVersion7();
            SnapshotVersion V(string method, string rule, Dictionary<string, bool> flags) => new(Guid.CreateVersion7(), new DateOnly(2026, 1, 1), null, method, null, [], null, rule, null, null, flags, null);
            var components = new List<SnapshotComponent>
            {
                new(Basic, "BASIC", "earning", 1, [V("fixed", "calendar_days", new() { ["test_base"] = true })]),
                new(Bonus, "BONUS", "earning", 2, [V("manual", "none", new() { ["test_base"] = true })]),
                new(Tax, "TEST_TAX", "deduction", 7, [V("manual", "none", new() { ["statutory"] = true, [TaxCalculation.IncomeTaxFlag] = true })]),
                new(Loan, "LOAN", "deduction", 8, [V("manual", "none", [])]),
                new(Payment, "EARLY", "earning", 9, [V("manual", "none", [])]),
                new(Recovery, "ALREADY_PAID", "deduction", 10, [V("manual", "none", RecoveryFlags)]),
            };
            var rows = new[] { Basic, Tax }.Select((c, i) => new SnapshotStructureRow(Guid.CreateVersion7(), structure, c, i, null, null, false, "PKR", new DateOnly(2026, 1, 1), null)).ToList();
            return new PaySnapshot(
                engine,
                new SnapshotRun(Guid.CreateVersion7(), Early is null ? PayRunKinds.Regular : PayRunKinds.EarlySalary, Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 2026, 10, Start, End, "PKR", 2,
                    PayRounding.HalfAwayFromZero),
                new SnapshotEmployment(Guid.CreateVersion7(), "permanent", new DateOnly(2026, 1, 1), null, [new DateRange(Start, End)]),
                [],
                new SnapshotDays(false, []),
                [new SnapshotCompensation(Guid.CreateVersion7(), structure, new DateOnly(2026, 1, 1), null, "PKR", [new SnapshotCompensationLine(Basic, 60_000m, null, null)])],
                rows, components, [], [.. Inputs], [], new Dictionary<string, JsonElement>())
            {
                Scope = Early is null ? null : PayMemberScopes.EarlySalary, EarlySalary = Early, RecoveryCapPercent = CapPercent,
            };
        }

        public PayCalculation Calculate() => PayEngine.Calculate(Build(), [new TenPercent()]);
    }

    /// <summary>TEST ONLY: 10% of what is flagged test_base.</summary>
    private sealed class TenPercent : IStatutoryCalculator
    {
        public string Code => "income_tax";

        public bool AppliesTo(StatutoryComponent component) => component.Flags.GetValueOrDefault("statutory");

        public Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, JsonElement>>(new Dictionary<Guid, JsonElement>());

        public StatutoryOutcome Calculate(StatutoryContext context) => new(context.Lines.Where(l => l.Flags.GetValueOrDefault("test_base")).Sum(l => l.Amount) * 0.10m, null, ["10% (TEST)"]);
    }

    private static decimal Line(PayCalculation c, string code) => c.Lines.Where(l => l.Code == code).Sum(l => l.Amount);

    private static string Problems(PayCalculation c) => string.Join(", ", c.Problems.Select(p => p.Key + ":" + p.Subject));

    // ------------------------------------------------------------------ the early run

    [Theory]
    [InlineData(100, null, 54_000)] // gross 60,000 − tax 6,000 = 54,000 projected; all of it
    [InlineData(80, null, 43_200)] // 80% of 54,000
    [InlineData(null, 30_000, 30_000)] // up to 30,000
    [InlineData(null, 90_000, 54_000)] // a cap above the net pays the net
    public void CR_201_an_early_release_pays_the_agreed_part_of_the_projected_net_as_its_only_line(int? share, int? cap, int paid)
    {
        var month = new Month().ReleaseOf(share, cap);
        var result = month.Calculate();
        Assert.True(result.Complete, Problems(result));
        var line = Assert.Single(result.Lines);
        Assert.Equal(("EARLY", (decimal)paid, false), (line.Code, line.Amount, line.Statutory));
        Assert.Equal(((decimal)paid, 0m, (decimal)paid, 0m), (result.Gross, result.Deductions, result.Net, result.EmployerCost));
        Assert.Equal((0m, 0m), (result.WorkedDays, result.PaidDays)); // no reader of results can take the projection for a paid month (R-2102)

        // The projection is the month a regular run would work out, tax included, and stays outside the result.
        var projection = result.Projection!;
        Assert.Equal((60_000m, 6_000m, 54_000m), (projection.Gross, projection.Deductions, projection.Net));
        Assert.Equal((6_000m, 0m), EarlySalaryRules.Provisional(month.Build(), projection));
        Assert.Empty(result.Facts);
    }

    [Fact]
    public void CR_201_the_trace_says_provisional_from_when_the_days_are_assumed_and_keeps_the_projected_lines()
    {
        var month = new Month().ReleaseOf(100m);
        var snapshot = month.Build();
        using var trace = JsonDocument.Parse(PayTraceDocument.Build(snapshot, PayEngine.Calculate(snapshot, [new TenPercent()]), PaySnapshotCodec.Hash(PaySnapshotCodec.Canonical(snapshot))));
        var early = trace.RootElement.GetProperty("earlySalary");
        Assert.True(early.GetProperty("provisional").GetBoolean());
        Assert.Equal(("2027-04-20", "2027-04-21", 10), (early.GetProperty("releaseDate").GetString(), early.GetProperty("projectedFrom").GetString(), early.GetProperty("assumedDays").GetArrayLength()));
        Assert.Equal(["BASIC", "TEST_TAX"], early.GetProperty("projection").GetProperty("lines").EnumerateArray().Select(l => l.GetProperty("code").GetString()!).ToList());

        // The snapshot round-trips, so a stored early result can be worked out again to the same bytes (FR-HRM-PAY-07).
        var again = PaySnapshotCodec.Read(PaySnapshotCodec.Canonical(snapshot));
        Assert.Equal(PaySnapshotCodec.Canonical(snapshot), PaySnapshotCodec.Canonical(again));
        Assert.Equal(54_000m, PayEngine.Calculate(again, [new TenPercent()]).Net);
    }

    [Fact]
    public void CR_201_nothing_is_paid_early_when_the_projection_is_incomplete_leaves_nothing_or_names_a_component_that_counts_in_a_base()
    {
        // No calculator for TEST_TAX: incomplete, never a payment without tax worked out.
        var missing = PayEngine.Calculate(new Month().ReleaseOf(100m).Build(), []);
        Assert.False(missing.Complete);
        Assert.Contains(missing.Problems, p => p.Key == PayEngine.StatutoryCalculatorMissing);
        Assert.Empty(missing.Lines);

        // 60,000 − 6,000 − 54,000 = 0: nothing to pay early.
        var nothing = new Month();
        nothing.Amount(nothing.Loan, 54_000m).ReleaseOf(100m);
        Assert.Contains(nothing.Calculate().Problems, p => p.Key == PayEngine.EarlyNothing);

        // A payment component that is taxed (BONUS) is refused, whatever the run was created with.
        var taxed = new Month().ReleaseOf(100m);
        taxed.Early = taxed.Early! with { PaymentComponentId = taxed.Bonus };
        Assert.Contains(taxed.Calculate().Problems, p => p.Key == PayEngine.EarlyComponent && p.Subject == "BONUS");
    }

    // ------------------------------------------------------------------ month end

    [Fact]
    public void CR_201_FR_XM_27_a_full_early_payment_and_no_change_leaves_a_month_end_net_of_zero_and_the_same_tax()
    {
        // 60,000 − 6,000 = 54,000, already paid 54,000: net 0. The tax is that of a month without any early payment.
        var result = new Month().Due(54_000m).Calculate();
        Assert.True(result.Complete, Problems(result));
        Assert.Equal((60_000m, 6_000m, 54_000m, 0m), (result.Gross, Line(result, "TEST_TAX"), Line(result, "ALREADY_PAID"), result.Net));
        Assert.Equal(6_000m, Line(new Month().Calculate(), "TEST_TAX"));
    }

    [Fact]
    public void CR_201_unpaid_days_after_a_full_early_payment_carry_the_rest_forward_and_the_net_is_never_negative()
    {
        // Paid early 54,000. Then 3 unpaid days: 27 days = 54,000 gross, tax 5,400, net 48,600. Taken 48,600, carried forward 5,400, net 0.
        var release = Guid.CreateVersion7();
        var result = new Month { CapPercent = 10m }.Unpaid(22, 23, 24).Due(54_000m, release: release).Calculate();
        Assert.True(result.Complete, Problems(result));
        Assert.Equal((54_000m, 5_400m, 48_600m, 0m), (result.Gross, Line(result, "TEST_TAX"), Line(result, "ALREADY_PAID"), result.Net)); // the cap does not hold back pay already received
        var taken = Assert.Single(result.EarlyReleases);
        Assert.Equal((release, (DateOnly?)null, 54_000m, 48_600m, 5_400m), (taken.ReleaseId, taken.PeriodStart, taken.Balance, taken.Taken, taken.CarriedForward));
    }

    [Fact]
    public void CR_201_a_bonus_after_a_partial_early_payment_is_paid_at_month_end_with_its_tax()
    {
        // 80% early = 43,200. Then a bonus of 10,000: gross 70,000, tax 7,000, net 63,000 − 43,200 = 19,800.
        var month = new Month();
        var result = month.Amount(month.Bonus, 10_000m).Due(43_200m).Calculate();
        Assert.Equal((70_000m, 7_000m, 43_200m, 19_800m), (result.Gross, Line(result, "TEST_TAX"), Line(result, "ALREADY_PAID"), result.Net));
        Assert.Equal(0m, result.EarlyReleases.Single().CarriedForward);
    }

    [Theory]
    [InlineData(20, 0, 5_400, 5_400, 0)] // cap 20% of 60,000 = 12,000: the whole 5,400
    [InlineData(5, 0, 5_400, 3_000, 2_400)] // cap 5% = 3,000: in part, the rest next month (R-2096)
    [InlineData(20, 10_000, 5_400, 2_000, 3_400)] // one cap, loans first: 12,000 − 10,000 = 2,000 (R-2097)
    [InlineData(20, 12_000, 5_400, 0, 5_400)] // the loan uses the whole cap
    [InlineData(null, 0, 70_000, 54_000, 16_000)] // no cap set: up to the net, never below zero (R-2098)
    public void CR_201_R_2096_a_carried_balance_is_taken_in_part_under_the_cap_the_loans_share(int? cap, int loan, int carried, int taken, int left)
    {
        var month = new Month { CapPercent = cap };
        if (loan > 0)
        {
            month.Amount(month.Loan, loan, PayEngine.RecoveryProvider);
        }

        var result = month.Due(carried, new DateOnly(2027, 3, 1)).Calculate();
        Assert.True(result.Complete, Problems(result));
        var entry = Assert.Single(result.EarlyReleases);
        Assert.Equal(((decimal)taken, (decimal)left), (entry.Taken, entry.CarriedForward));
        Assert.Equal(54_000m - loan - taken, result.Net);
        Assert.True(result.Net >= 0m);
        Assert.Equal(taken > 0 ? 1 : 0, result.Lines.Count(l => l.Code == "ALREADY_PAID" && l.PeriodStart == new DateOnly(2027, 3, 1))); // named by the month it was paid early
    }

    [Fact]
    public void CR_201_this_months_release_comes_first_then_the_carried_ones_oldest_first()
    {
        // Net 54,000; cap 10% of 60,000 = 6,000. This month's 50,000 whole; left 4,000: the February balance 1,500 whole, the March balance 5,000 in part: 2,500 (the net), then nothing.
        var result = new Month { CapPercent = 10m }.Due(5_000m, new DateOnly(2027, 3, 1)).Due(1_500m, new DateOnly(2027, 2, 1)).Due(50_000m).Calculate();
        Assert.Equal([(null, 50_000m), (new DateOnly(2027, 2, 1), 1_500m), (new DateOnly(2027, 3, 1), 2_500m)], result.EarlyReleases.Select(e => (e.PeriodStart, e.Taken)).ToList());
        Assert.Equal(0m, result.Net);
    }

    [Fact]
    public void CR_201_R_2101_a_recovery_component_that_sets_a_flag_or_carries_another_amount_stops_the_employee()
    {
        var flagged = new Month { RecoveryFlags = new() { ["test_base"] = true } }.Due(1_000m).Calculate();
        Assert.Contains(flagged.Problems, p => p.Key == PayEngine.EarlyComponent && p.Subject == "ALREADY_PAID");
        var shared = new Month();
        Assert.Contains(shared.Amount(shared.Recovery, 500m).Due(1_000m).Calculate().Problems, p => p.Key == PayEngine.EarlyComponent);
    }

    [Fact]
    public void CR_201_R_2528_a_cap_larger_than_an_amount_column_holds_is_refused_in_words()
    {
        var day = new DateOnly(2031, 3, 10);
        var input = new EarlySalaryInput(day, null, 10_000_000_000_000_000m, "TEST", Guid.NewGuid(), Guid.NewGuid());
        var errors = EarlySalaryRules.Validate(input, true, day, new DateOnly(2031, 3, 1), new DateOnly(2031, 3, 31), 2);
        Assert.Equal(EarlySalaryRules.CapPositive, Assert.Single(errors["earlySalary.capAmount"]));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-PAY-13")]
    public void R_2177_comparisons_are_made_before_already_paid_and_an_early_payment_is_no_cause_of_a_change()
    {
        // 48,000 of 60,000 was paid early: the run pays 12,000 and compares 60,000 with 60,000.
        Assert.False(PayVarianceRules.DualRequired(12_000m, null, 60_000m, 10m, 48_000m));
        Assert.True(PayVarianceRules.DualRequired(12_000m, null, 60_000m, 10m));
        // The approval threshold looks at the 60,000 too: 50,000 is passed although 12,000 is paid out; 60,000 is not above 60,000.
        Assert.True(PayVarianceRules.DualRequired(12_000m, 50_000m, null, 0m, 48_000m));
        Assert.False(PayVarianceRules.DualRequired(12_000m, 50_000m, null, 0m));
        Assert.False(PayVarianceRules.DualRequired(12_000m, 60_000m, 60_000m, 10m, 48_000m));
        Assert.True(PayVarianceRules.DualRequired(30_000m, null, 60_000m, 10m, 48_000m)); // 78,000 against 60,000 is a real change
        var month = new Month();
        var (before, now) = (month.Build(), month.Due(48_000m).Build());
        Assert.Empty(PayVarianceRules.Causes(before, now, statutoryChanged: false));
        Assert.Equal([VarianceCauses.Inputs], PayVarianceRules.Causes(before, month.Amount(month.Bonus, 1m).Build(), statutoryChanged: false));
    }

    [Fact]
    public void FR_XM_05_a_snapshot_without_an_early_payment_keeps_its_bytes()
    {
        var text = System.Text.Encoding.UTF8.GetString(PaySnapshotCodec.Canonical(new Month().Build()));
        Assert.DoesNotContain("earlySalary", text, StringComparison.Ordinal);
        var snapshot = new Month().Build();
        using var trace = JsonDocument.Parse(PayTraceDocument.Build(snapshot, PayEngine.Calculate(snapshot, [new TenPercent()]), PaySnapshotCodec.Hash(PaySnapshotCodec.Canonical(snapshot))));
        Assert.False(trace.RootElement.TryGetProperty("earlySalary", out _));
        Assert.False(trace.RootElement.TryGetProperty("earlyReleases", out _));
    }

    // ------------------------------------------------------------------ the request

    private static readonly EarlySalaryInput Good = new(Release, 100m, null, "Eid", Guid.CreateVersion7(), Guid.CreateVersion7());

    [Fact]
    public void CR_201_the_terms_have_no_default_and_exactly_one_of_share_and_cap_and_one_way_to_say_who()
    {
        Dictionary<string, string[]> Check(EarlySalaryInput i, bool named = true) => EarlySalaryRules.Validate(i, named, Release, Start, End, 2);
        Assert.Empty(Check(Good));
        Assert.Equal(["earlySalary.paymentComponentId", "earlySalary.reason", "earlySalary.recoveryComponentId", "earlySalary.releaseDate", "earlySalary.sharePercent", "employmentIds"],
            Check(new EarlySalaryInput(null, null, null, null, null, null), named: false).Keys.Order(StringComparer.Ordinal).ToList());
        Assert.Equal([EarlySalaryRules.ShareOrCap], Check(Good with { CapAmount = 5m })["earlySalary.sharePercent"]);
        Assert.Equal([EarlySalaryRules.ShareRange], Check(Good with { SharePercent = 100.5m })["earlySalary.sharePercent"]);
        Assert.Equal([EarlySalaryRules.ShareRange], Check(Good with { SharePercent = 0m })["earlySalary.sharePercent"]);
        Assert.Equal([EarlySalaryRules.CapPositive], Check(Good with { SharePercent = null, CapAmount = 10.005m })["earlySalary.capAmount"]);
        // R-2173: from the day the run is made to the period's last day, which is allowed; yesterday and the next month are not.
        Assert.Empty(Check(Good with { ReleaseDate = End }));
        foreach (var outside in new[] { Start.AddDays(-1), Release.AddDays(-1), End.AddDays(1) })
        {
            Assert.Equal([EarlySalaryRules.ReleaseDateOutside], Check(Good with { ReleaseDate = outside })["earlySalary.releaseDate"]);
        }

        Assert.Equal([EarlySalaryRules.WhoOnce], Check(Good with { UnitIds = [Guid.CreateVersion7()] })["employmentIds"]); // named and by unit
        Assert.Empty(Check(Good with { UnitIds = [Guid.CreateVersion7()] }, named: false));
    }

    // ------------------------------------------------------------------ kinds, journal and texts

    [Fact]
    public void FR_XM_26_FR_XM_27_an_early_run_never_locks_attendance_never_pays_the_period_and_is_no_income()
    {
        Assert.Contains(PayRunKinds.EarlySalary, PayRunKinds.OffCycle);
        Assert.False(PayRunKinds.LocksAttendance(PayRunKinds.EarlySalary));
        Assert.False(PayRunKinds.PaysPeriod(PayRunKinds.EarlySalary));
        Assert.False(PayRunKinds.PassThrough(PayRunKinds.EarlySalary));
        Assert.Equal([PayRunKinds.HeldRelease, PayRunKinds.EarlySalary], PayRunKinds.NotIncome);
    }

    [Theory]
    [InlineData("early_salary", "2027-04-20", JournalFactRules.KindEarlySalaryPayment)]
    [InlineData("regular", "2027-04-30", JournalFactRules.KindComponent)]
    public void FR_HRM_PAY_30_the_journal_books_an_early_payment_on_its_release_date_under_a_kind_of_its_own(string kind, string date, string expected)
    {
        var component = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["pay_run_id"] = Guid.NewGuid(), ["company_id"] = Guid.NewGuid(), ["run_no"] = "R-9", ["kind"] = kind, ["period_end"] = "2027-04-30", ["payment_date"] = "2027-04-30", ["release_date"] = "2027-04-20",
            ["currency_code"] = "PKR", ["by_component"] = new[] { new Dictionary<string, object?> { ["component_id"] = component, ["code"] = "EARLY", ["amount"] = 54_000m } },
            ["by_allocation"] = new[] { new Dictionary<string, object?> { ["component_id"] = component, ["department_id"] = null, ["cost_center_ref"] = null, ["project"] = null, ["amount"] = 54_000m } },
        });
        using var doc = JsonDocument.Parse(json);
        var draft = JournalFactRules.FromRunFinalized(doc.RootElement, new Dictionary<Guid, string>(), out _);
        var fact = Assert.Single(draft!.Facts);
        Assert.Equal((expected, 54_000m), (fact.Kind, fact.Amount));
        Assert.Equal(date, draft.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void FR_KRN_LOC_01_every_early_salary_key_has_an_English_and_a_different_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var contracts = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts");
        IEnumerable<string> files = ["Erp.Hrm.Application/Payroll/EarlySalaryRules.cs", "Erp.Hrm.Infrastructure/Payroll/EarlySalary/EarlySalaryRuns.cs"];
        var keys = files.SelectMany(f => File.ReadAllLines(Path.Combine(root, "src/Modules/Hrm", f)))
            .Where(l => l.Contains("public const string", StringComparison.Ordinal) && l.Contains("= P + \"", StringComparison.Ordinal))
            .Select(l => "errors.hrm.pay.early." + l[(l.IndexOf("P + \"", StringComparison.Ordinal) + 5)..l.LastIndexOf('"')]).ToList();
        Assert.Equal(23, keys.Count);
        void Both(string folder, string file, params IEnumerable<string>[] groups)
        {
            var (en, ur) = (Read(Path.Combine(contracts, folder, "Localization", file + ".en.json")), Read(Path.Combine(contracts, folder, "Localization", file + ".ur.json")));
            Assert.All(groups.SelectMany(g => g), k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k) && en[k] != ur[k], k));
        }

        Both("Payroll", "pay", keys, [PayEngine.EarlyComponent, PayEngine.EarlyNothing, "errors.hrm.pay.early.switch_changed", "hrm.pay.change.detail.early_release_on", "hrm.pay.change.detail.early_release_off"]);
        Both("Payroll", "settlement", ["errors.hrm.settlement.early_salary_changed", "errors.hrm.settlement.writeoff_grew"]);
        Both("Separations", "separations", ["hrm.separation.open.early_salary"]);
        Both("Compliance", "compliance", [Erp.Hrm.Application.Compliance.ReturnErrors.RunEarlySalary]);
    }

    [Fact]
    public void S192_R_2780_FR_HRM_PAY_15_a_later_payroll_of_the_first_company_can_pay_only_a_day_before_the_move_that_nobody_paid_or_closed()
    {
        var may = (new DateOnly(2027, 5, 1), new DateOnly(2027, 5, 31));
        var june = (new DateOnly(2027, 6, 1), new DateOnly(2027, 6, 30));
        Assert.False(EarlySalaryRules.DayLeft(End, new DateOnly(2027, 4, 16), [])); // gone during the month
        Assert.False(EarlySalaryRules.DayLeft(End, new DateOnly(2027, 5, 1), [])); // gone with the month
        Assert.True(EarlySalaryRules.DayLeft(End, new DateOnly(2027, 5, 2), [])); // one day of May is left
        Assert.True(EarlySalaryRules.DayLeft(End, new DateOnly(2027, 6, 1), [])); // May is still to be paid
        Assert.False(EarlySalaryRules.DayLeft(End, new DateOnly(2027, 6, 1), [may])); // May is locked
        Assert.True(EarlySalaryRules.DayLeft(End, new DateOnly(2027, 7, 1), [may])); // June is left
        Assert.True(EarlySalaryRules.DayLeft(End, new DateOnly(2027, 7, 1), [june])); // May is left, although June is locked
        Assert.False(EarlySalaryRules.DayLeft(End, new DateOnly(2027, 7, 1), [june, may]));
    }
}
