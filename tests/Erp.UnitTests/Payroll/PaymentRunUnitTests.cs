using System.Text.Json;
using Erp.CodeGen;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.UnitTests.Payroll;

/// <summary>
/// The off-cycle kinds of slice S1.62b as pure rules (Build items 8, 10 and 12; R-179, R-385, FR-HRM-PAY-09, FR-HRM-EXP-06, FR-XM-05): what each kind pays, the engine's
/// pass-through scope of a held-salary release (the held net paid unchanged: no structure, no employment day needed, no statutory calculator ever asked), and the journal's fact
/// kinds of the two runs. Every value is worked out by hand in the test's comment. <b>Every component and number here is FICTIONAL and for tests only.</b>
/// </summary>
public sealed class PaymentRunUnitTests
{
    private static readonly DateOnly Start = new(2027, 4, 1);
    private static readonly DateOnly End = new(2027, 4, 30);

    /// <summary>Stands for BASIC, a component whose version sets the flag <c>taxable</c>, in <see cref="Build"/>'s inputs.</summary>
    private static readonly Guid Taxable = new("00000000-0000-0000-0000-000000000001");

    [Fact]
    public void S162b_FR_XM_26_the_payment_run_kinds_pay_only_their_own_inputs_lock_no_attendance_and_only_a_held_release_passes_amounts_through()
    {
        Assert.Contains(PayRunKinds.ExpensePayment, PayRunKinds.All);
        Assert.Contains(PayRunKinds.HeldRelease, PayRunKinds.All);
        Assert.Contains(PayRunKinds.ExpensePayment, PayRunKinds.OffCycle);
        Assert.Contains(PayRunKinds.HeldRelease, PayRunKinds.OffCycle);
        foreach (var kind in new[] { PayRunKinds.ExpensePayment, PayRunKinds.HeldRelease })
        {
            Assert.False(PayRunKinds.PaysPeriod(kind), kind);
            Assert.False(PayRunKinds.LocksAttendance(kind), kind);
        }

        Assert.Equal([PayRunKinds.HeldRelease], PayRunKinds.All.Where(PayRunKinds.PassThrough).ToList());
    }

    /// <summary>TEST ONLY: a release component (reimbursement, no flag), BASIC fixed 100,000 and a statutory TEST_TAX in the structure (a pass-through employee never uses them).</summary>
    private static (PaySnapshot Snapshot, Guid Release, Guid Tax) Build(string? scope, params PayInputItem[] inputs)
    {
        var release = Guid.CreateVersion7();
        var basic = Guid.CreateVersion7();
        var tax = Guid.CreateVersion7();
        var structure = Guid.CreateVersion7();
        SnapshotVersion V(string method, Dictionary<string, bool> flags) => new(Guid.CreateVersion7(), new DateOnly(2026, 1, 1), null, method, null, [], null, "none", null, null, flags, null);
        var components = new List<SnapshotComponent>
        {
            new(release, "RELEASE", "reimbursement", 5, [V("manual", [])]),
            new(basic, "BASIC", "earning", 1, [V("fixed", new() { ["taxable"] = true })]),
            new(tax, "TEST_TAX", "deduction", 9, [V("fixed", new() { ["statutory"] = true })]),
        };
        var rows = new[] { basic, tax }.Select((c, i) => new SnapshotStructureRow(Guid.CreateVersion7(), structure, c, i, null, null, false, "PKR", new DateOnly(2026, 1, 1), null)).ToList();
        var snapshot = new PaySnapshot(
            PayEngine.Version,
            new SnapshotRun(Guid.CreateVersion7(), PayRunKinds.HeldRelease, Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), 2026, 10, Start, End, "PKR", 2, PayRounding.HalfAwayFromZero),
            new SnapshotEmployment(Guid.CreateVersion7(), "permanent", new DateOnly(2026, 1, 1), new DateOnly(2027, 2, 28), []), // left before the period: no employed day
            [],
            new SnapshotDays(false, []),
            [new SnapshotCompensation(Guid.CreateVersion7(), structure, new DateOnly(2026, 1, 1), null, "PKR", [new SnapshotCompensationLine(basic, 100_000m, null, null)])],
            rows,
            components,
            [],
            [.. inputs.Select(i => i with { ComponentId = i.ComponentId == Guid.Empty ? release : i.ComponentId == Guid.AllBitsSet ? tax : i.ComponentId == Taxable ? basic : i.ComponentId })],
            [],
            new Dictionary<string, JsonElement>()) { Scope = scope };
        return (snapshot, release, tax);
    }

    private static PayInputItem Held(decimal amount, DateOnly period, Guid? component = null) =>
        new(Guid.Empty, "held_release", "hrm.salary_holds", Guid.CreateVersion7(), ComponentId: component ?? Guid.Empty, Amount: amount, PeriodStart: period);

    [Fact]
    public void FR_HRM_PAY_09_FR_XM_05_S162b_a_pass_through_employee_is_paid_each_held_net_unchanged_with_no_statutory_component_even_after_leaving()
    {
        var calculator = new CountingTax();
        // By hand: two holds of a leaver (January 38,250.50 and February 40,000.00); lines exactly those, each naming its period; gross (reimbursement) 78,250.50, no deduction,
        // net 78,250.50; BASIC (the structure) and TEST_TAX (statutory) are never worked out; the calculator is never asked; no employed day is needed.
        var (snapshot, release, _) = Build(PayMemberScopes.PassThrough, Held(38_250.50m, new DateOnly(2027, 1, 1)), Held(40_000m, new DateOnly(2027, 2, 1)));
        Assert.True(snapshot.PassThrough && snapshot.InputsOnly);
        var result = PayEngine.Calculate(snapshot, [calculator]);
        Assert.True(result.Complete, string.Join(", ", result.Problems.Select(p => p.Key + ":" + p.Subject)));
        Assert.Equal([("RELEASE", 38_250.50m, (DateOnly?)new DateOnly(2027, 1, 1)), ("RELEASE", 40_000m, new DateOnly(2027, 2, 1))],
            result.Lines.Select(l => (l.Code, l.Amount, l.PeriodStart)).ToList());
        Assert.All(result.Lines, l => Assert.Equal(release, l.ComponentId));
        Assert.Equal((0m, 78_250.50m, 0m, 78_250.50m), (result.Gross, result.Reimbursements, result.Deductions, result.Net));
        Assert.Equal(0, calculator.Calls);
        Assert.Contains(result.Trace, t => t.Step == "pass_through");

        // The same snapshot as an inputs-only (bonus-like) employee: not employed in the period, so incomplete; the pass-through scope is what pays a leaver's held salary.
        var (inputsOnly, _, _) = Build(PayMemberScopes.Inputs, Held(40_000m, new DateOnly(2027, 2, 1)));
        Assert.Contains(PayEngine.Calculate(inputsOnly, [calculator]).Problems, p => p.Key == PayEngine.NotEmployed);
    }

    [Fact]
    public void FR_XM_05_S162b_a_pass_through_amount_is_a_finished_amount_never_a_rate_a_fraction_of_the_minor_unit_or_a_statutory_component()
    {
        // 40,000.005 is not an amount in rupees and paisa: it was not worked out by a locked run, so the employee is incomplete (never rounded here).
        var fraction = PayEngine.Calculate(Build(PayMemberScopes.PassThrough, Held(40_000.005m, Start)).Snapshot, []);
        Assert.Contains(fraction.Problems, p => p.Key == PayEngine.InputRateMissing);
        Assert.Empty(fraction.Lines);

        // An amount on a statutory component is refused (tax and contributions were the held run's).
        var statutory = PayEngine.Calculate(Build(PayMemberScopes.PassThrough, Held(10m, Start, Guid.AllBitsSet)).Snapshot, []);
        Assert.Contains(statutory.Problems, p => p.Key == PayEngine.InputOnStatutory);

        // Review S1.62 finding 6: a component whose version paid sets any flag (here taxable) is refused when the run is calculated, not only when it is made.
        var flagged = PayEngine.Calculate(Build(PayMemberScopes.PassThrough, Held(10m, Start, Taxable)).Snapshot, []);
        Assert.Contains(flagged.Problems, p => p.Key == PayEngine.PassThroughFlagged && p.Subject == "BASIC");
        Assert.Empty(flagged.Lines);

        // A units-only input has no amount to pass on.
        var units = PayEngine.Calculate(Build(PayMemberScopes.PassThrough, new PayInputItem(Guid.Empty, "held_release", "hrm.salary_holds", Guid.CreateVersion7(), ComponentId: Guid.Empty, Units: 2m)).Snapshot, []);
        Assert.Contains(units.Problems, p => p.Key == PayEngine.InputRateMissing);
    }

    [Theory]
    [InlineData("regular", JournalFactRules.KindComponent)]
    [InlineData("bonus", JournalFactRules.KindComponent)]
    [InlineData(null, JournalFactRules.KindComponent)]
    [InlineData("expense_payment", JournalFactRules.KindExpenseReimbursement)]
    [InlineData("held_release", JournalFactRules.KindHeldSalaryRelease)]
    public void FR_HRM_PAY_30_S162b_the_facts_of_an_expense_payment_and_a_held_release_run_have_kinds_of_their_own(string? kind, string expected)
    {
        var component = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["pay_run_id"] = Guid.NewGuid(), ["company_id"] = Guid.NewGuid(), ["run_no"] = "R-9", ["kind"] = kind, ["period_end"] = "2027-04-30", ["currency_code"] = "PKR",
            ["by_component"] = new[] { new Dictionary<string, object?> { ["component_id"] = component, ["code"] = "RELEASE", ["amount"] = 40_000m } },
            ["by_allocation"] = new[] { new Dictionary<string, object?> { ["component_id"] = component, ["department_id"] = null, ["cost_center_ref"] = "CC-1", ["project"] = null, ["amount"] = 40_000m } },
        });
        using var doc = JsonDocument.Parse(json);
        var draft = JournalFactRules.FromRunFinalized(doc.RootElement, new Dictionary<Guid, string>(), out _);
        var fact = Assert.Single(draft!.Facts);
        Assert.Equal((expected, "RELEASE", "CC-1", 40_000m), (fact.Kind, fact.Key, fact.Allocation, fact.Amount));
        Assert.Equal(expected, JournalFactRules.FactKindOf(kind));
    }

    [Fact]
    public void S162b_every_new_key_has_an_English_and_a_different_Urdu_text()
    {
        var root = RepositoryRoot.Find(AppContext.BaseDirectory);
        static Dictionary<string, string> Read(string path) => JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))!;
        var pay = Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Contracts/Payroll/Localization");
        var (en, ur) = (Read(Path.Combine(pay, "pay.en.json")), Read(Path.Combine(pay, "pay.ur.json")));
        var keys = File.ReadAllLines(Path.Combine(root, "src/Modules/Hrm/Erp.Hrm.Infrastructure/Payroll/OffCycle/OffCycleRunCreator.Payments.cs"))
            .Where(l => l.Contains("public const string", StringComparison.Ordinal) && l.Contains("P + \"", StringComparison.Ordinal))
            .Select(l => "errors.hrm.pay.run." + l[(l.IndexOf("P + \"", StringComparison.Ordinal) + 5)..l.LastIndexOf('"')]).ToList();
        Assert.Equal(7, keys.Count);
        string[] more = ["errors.hrm.pay.hold.pay_with_unknown", "errors.hrm.pay.reversal.payment_run", "hrm.pay.hold.paid_with.separate_run", "permissions." + OffCyclePermissions.ExpensePaymentCreate,
            PayEngine.PassThroughFlagged, "errors.hrm.pay.run.reopen_released"];
        Assert.All(keys.Concat(more), k => Assert.True(en.ContainsKey(k) && ur.ContainsKey(k) && en[k] != ur[k], k));
    }

    /// <summary>A test-only calculator that counts how often it is asked (a pass-through employee must never ask it). Not a statutory rule of any country.</summary>
    private sealed class CountingTax : IStatutoryCalculator
    {
        public int Calls { get; private set; }

        public string Code => "test_tax";

        public bool AppliesTo(StatutoryComponent component) => component.Flags.GetValueOrDefault("statutory");

        public Task<IReadOnlyDictionary<Guid, JsonElement>> FreezeAsync(StatutoryFreezeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, JsonElement>>(new Dictionary<Guid, JsonElement>());

        public StatutoryOutcome Calculate(StatutoryContext context)
        {
            Calls++;
            return new StatutoryOutcome(1m, null, []);
        }
    }
}
