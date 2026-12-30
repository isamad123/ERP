#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Documents;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Load;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.PayRuns;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Documents.Templates;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>A person of the script in the test customer.</summary>
internal sealed record Hired(Story Story, Guid Employment, Guid User);

/// <summary>
/// The fictional company of the year simulation (slice S1.83, CR-202 part 1), set up through the real API on a customer and host of its own: the pay structure, the TEST ONLY rules of
/// <see cref="TestRules"/> (tax, contributions, leave, attendance, loans, settlement, fund), the people who act (HR, payroll, checkers, approvers, finance, a payment officer) and the line
/// manager of everybody. The clock is the harness's, moved only forward to the script's dates (<see cref="At"/>).
/// </summary>
internal sealed partial class YearCompany : IAsyncDisposable
{
    private static readonly string[] Permanent = ["permanent"];
    private static readonly object[] Everybody = [new { attribute = "employee_type", @operator = "in", values = Permanent }];

    private readonly AccessHarness _h;
    private readonly TenancyFixture _fx;
    private JobRig _jobs = null!;
    private JobWorker _worker = null!;
    private EventDispatcher _dispatcher = null!;
    private Guid _managerUser;
    private Guid _manager;
    private (Guid OrgUnit, Guid Branch) _place;
    private Guid _shift;
    private AsyncServiceScope? _engineScope;

    private YearCompany(AccessHarness h, TenancyFixture fx, YearScript script)
    {
        _h = h;
        _fx = fx;
        Script = script;
    }

    public YearScript Script { get; }

    public AccessHarness Harness => _h;

    public PayRunRig Pay { get; private set; } = null!;

    public Guid Company => Pay.Company;

    public Guid ManagerEmployment => _manager;

    /// <summary>HR and payroll set-up: every HR permission, salary fields editable (prepares; never approves what it made).</summary>
    public Guid Hr { get; private set; }

    /// <summary>A second HR administrator, a payroll manager who checks, two payroll managers who ask, the payroll approver, two finance approvers.</summary>
    public Guid SecondHr { get; private set; }

    public Guid Asker { get; private set; }

    public Guid Checker { get; private set; }

    public Guid Holder { get; private set; }

    public Guid RunApprover { get; private set; }

    public Guid Finance { get; private set; }

    public Guid SecondFinance { get; private set; }

    /// <summary>Makes, validates and downloads payment batches; <see cref="Marker"/> marks their lines paid and loads the bank's reply (whoever made a batch does not).</summary>
    public Guid Officer { get; private set; }

    public Guid Marker { get; private set; }

    public Dictionary<string, (Guid Id, string Code)> Components { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Guid> LeaveTypes { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Guid> LoanTypes { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Hired> People { get; } = new(StringComparer.Ordinal);

    public Guid Structure { get; private set; }

    public Guid ExpenseCategory { get; private set; }

    /// <summary>The TEST medical plans by whether their claims come with the salary (that one has the yearly limit) or wait for a payment run (G8).</summary>
    public Dictionary<bool, Guid> MedicalPlans { get; } = [];

    public Guid CompanyAccount { get; private set; }

    public Guid BankFileTemplate { get; private set; }

    public Guid Bank { get; private set; }

    public Guid OtherUnit { get; private set; }

    /// <summary>The departments by the script's words.</summary>
    public IReadOnlyDictionary<string, Guid> Departments => new Dictionary<string, Guid>(StringComparer.Ordinal) { [Units.Main] = _place.OrgUnit, [Units.Clock] = ClockUnit, [Units.Bonus] = BonusUnit, [Units.Other] = OtherUnit };

    public Guid BonusUnit { get; private set; }

    public Guid BonusPolicy { get; private set; }

    public const string FundScheme = "test_pf";

    public const string CompanyFund = "test_year_fund";

    public string Currency { get; private set; } = string.Empty;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The day the rules start: long before anybody of the script joined.</summary>
    public static DateOnly RulesFrom { get; } = new(2026, 7, 1);

    /// <summary>Moves the clock to a company date (Asia/Karachi) and hour; time never goes back.</summary>
    public void At(DateOnly day, int hour = 10)
    {
        var target = new DateTimeOffset(day.ToDateTime(new TimeOnly(hour, 0)), LoadGenerator.Karachi.GetUtcOffset(day.ToDateTime(new TimeOnly(hour, 0)))).ToUniversalTime();
        var by = target - _h.Clock.UtcNow;
        if (by > TimeSpan.Zero)
        {
            _h.Clock.Advance(by);
        }
    }

    /// <param name="h">The customer's harness.</param>
    /// <param name="fx">The database fixture.</param>
    /// <param name="script">The people of this company.</param>
    /// <param name="first">The first company of the group when this is the second one: the same customer, clock and currency (R-2371).</param>
    public static async Task<YearCompany> CreateAsync(AccessHarness h, TenancyFixture fx, YearScript script, YearCompany? first = null)
    {
        var y = new YearCompany(h, fx, script);
        y.At(YearScript.First, 6);

        // The calendar of the simulation lies ahead of the monthly partitions the migrations made: the rows go into the tables' default partitions.
        y._jobs = await JobRig.ForExistingAsync(fx, h.Code, h.Clock, Ct);
        var provider = y._jobs.Provider(extra: s =>
        {
            DocumentTestServices.Register(s, h.FilesRoot); // the certificates' PDFs: the same file store as the host's, and a printing browser that may run as root
            s.RemoveAll<PdfRendererOptions>();
            s.AddSingleton(new PdfRendererOptions(null, NoSandbox: true, TimeoutSeconds: 90, Parallel: 2));
        });
        y._worker = provider.GetRequiredService<JobWorker>();
        y._dispatcher = provider.GetRequiredService<EventDispatcher>();

        y.Pay = await PayRunRig.CreateAsync(h, fx, lanes: 1);
        if (first is not null)
        {
            await y.InCurrencyOfAsync(first);
        }

        await y.PeopleWhoActAsync();
        await y.PlacesAsync();
        await y.PayStructureAsync();
        await y.PartTwoPayAsync();
        await y.RulesAsync();
        await y.PaymentsSetUpAsync();
        var live = await y.PostAsync(y.Pay.Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = y.Company, overrideReason = "test company, not fully set up" }, Ct);
        Assert.True(live.Status == HttpStatusCode.OK, live.Body);
        foreach (var story in script.People.Where(s => s.Joined < YearScript.First))
        {
            await y.HireAsync(story);
        }

        await y.DispatchAsync();
        return y;
    }

    private async Task PeopleWhoActAsync()
    {
        var day = Pay.Today.AddDays(-1);
        Hr = await _h.UserAsync(Ct, null, "tenant_admin");
        var every = await _h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'hrm.%' or code like 'doc.%' or code like 'wf.%'", Ct);
        await _h.AssignAsync(Hr, await _h.RoleAsync(Ct, every, [("*", "all")], [("*", "class:salary", "editable")]), null, day, null, Ct);
        SecondHr = await _h.UserAsync(Ct, null, "hr_admin");
        Asker = await _h.UserAsync(Ct, null, "payroll_manager");
        Checker = await _h.UserAsync(Ct, null, "payroll_manager");
        Holder = await _h.UserAsync(Ct, null, "payroll_manager");
        RunApprover = await _h.UserAsync(Ct, null, "payroll_approver");
        Finance = await _h.UserAsync(Ct, null, "finance_approver");
        SecondFinance = await _h.UserAsync(Ct, null, "finance_approver");
        Officer = await _h.UserAsync(Ct);
        string[] rights =
        [
            "hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.payment_batches.create", "hrm.pay.bankfile.download", "hrm.pay.payment_status.import", "hrm.payment_lines.reissue",
            "hrm.payment_lines.reveal", "hrm.pay_runs.read", "hrm.pay.results.read", "hrm.employments.read", "doc.generated_documents.create", "doc.templates.generate_salary", "doc.templates.read",
        ];
        await _h.AssignAsync(Officer, await _h.RoleAsync(Ct, rights, [("*", "all")], [("*", "class:salary", "editable")]), null, day, null, Ct);
        Marker = await _h.UserAsync(Ct);
        await _h.AssignAsync(Marker, await _h.RoleAsync(Ct, ["hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.pay.payment_status.import", "hrm.pay_runs.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, day, null, Ct);
        await Pay.SettingAsync("hrm.bank_accounts.requires_approval", false);
        await Pay.SettingAsync("hrm.pay.hold_release_mode", "separate_run"); // releases may name a run of their own; the other way is named too
    }

    private async Task PlacesAsync()
    {
        _place = Pay.Place;
        OtherUnit = (Guid)(await _h.RowAsync("org.org_units", Company, null, Ct))["id"]!;
        BonusUnit = (Guid)(await _h.RowAsync("org.org_units", Company, null, Ct))["id"]!;
        Currency = (await _h.ScalarAsync<string>("select currency_code::text from hrm.pay_groups where id = $1", Ct, Pay.Group)).Trim();
        await _h.ExecAsync("update ref.currencies set decimals = 2 where code = $1", Ct, Currency); // the harness gives its companies odd currencies: money has two places here
        foreach (var taxYear in Script.Months.Select(YearScript.TaxYear).Append(YearScript.TaxYear(Script.Months[^1].AddMonths(12))).Distinct())
        {
            var made = await PostAsync(Pay.Manager, $"/api/hrm/pay-groups/{Pay.Group}/periods/generate", new { taxYear }, Ct);
            Assert.True(made.Status is HttpStatusCode.Created or HttpStatusCode.Conflict, made.Body);
        }

        // Everybody's line manager: an employment outside the pay group.
        _managerUser = await _h.UserAsync(Ct, null, "line_manager");
        _manager = await EmployAsync(YearScript.Day(2026, 8, 3), _place, null, null);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, _managerUser, _manager);
    }

    // ------------------------------------------------------------------ pay structure and rules

    private async Task PayStructureAsync()
    {
        var from = RulesFrom;
        object Version(string method, string proRata, object flags, string? formula = null, Guid[]? bases = null, string? treatment = null) =>
            new { validFrom = Iso(from), method, proRataRule = proRata, statutoryFlags = flags, formula, baseComponentIds = bases, taxTreatment = treatment };
        async Task Add(string part, string kind, int order, object version, bool oneTime = false) => Components[part] = await Pay.ComponentAsync(kind, order, version, oneTime);

        // G6 (R-3282): a part that is not taxed on purpose says so; payroll is then silent about it, and the figures are the same as without the word.
        await Add(Parts.Basic, "earning", 1, Version("fixed", "calendar_days", new { taxable = true, test_base = true, test_wage = true }));
        await Add(Parts.House, "earning", 2, Version("percent_of", "calendar_days", new { taxable = true }, bases: [Components[Parts.Basic].Id]));
        await Add(Parts.Fuel, "earning", 3, Version("fixed", "none", new { taxable = false }));
        await Add(Parts.Overtime, "earning", 4, Version("formula", "none", new { taxable = true }, "$overtime_hours * " + Num(TestRules.OvertimePerHour)));
        await Add(Parts.PaidOutLeave, "earning", 5, Version("formula", "none", new { taxable = true }, "$leave_encashment_days * " + Num(TestRules.PaidOutLeavePerDay)));
        await Add(Parts.Welfare, "deduction", 20, Version("fixed", "none", new { }));
        await Add(Parts.Late, "deduction", 21, Version("formula", "none", new { }, "$late_deductions * " + Num(TestRules.LatePerDay)));
        await Add(Parts.FundEmployee, "deduction", 30, Version("manual", "none", new { statutory = true, contribution = true }));
        await Add(Parts.FundEmployer, "employer_contribution", 31, Version("manual", "none", new { statutory = true, contribution = true }));
        await Add(Parts.SocialEmployee, "deduction", 32, Version("manual", "none", new { statutory = true, contribution = true }));
        await Add(Parts.SocialEmployer, "employer_contribution", 33, Version("manual", "none", new { statutory = true, contribution = true }));
        await Add(Parts.Tax, "deduction", 40, Version("manual", "none", new { statutory = true, income_tax = true }));
        var recurring = Components.ToList();

        await Add(Parts.Forgotten, "earning", 6, Version("manual", "none", new { taxable = true }), oneTime: true);
        await Add(Parts.Award, "earning", 7, Version("manual", "none", new { taxable = true }, treatment: "test_award"), oneTime: true);
        await Add(Parts.Spot, "earning", 8, Version("manual", "none", new { taxable = true }, treatment: "test_spot"), oneTime: true);
        await Add(Parts.Gratuity, "earning", 9, Version("manual", "none", new { taxable = false }), oneTime: true);
        await Add(Parts.LeaverLeave, "earning", 10, Version("manual", "none", new { taxable = false }), oneTime: true);
        await Add(Parts.AdvancePaid, "reimbursement", 11, Version("manual", "none", new { }), oneTime: true);
        await Add(Parts.Claim, "reimbursement", 12, Version("manual", "none", new { }), oneTime: true);
        await Add(Parts.Medical, "reimbursement", 14, Version("manual", "none", new { }), oneTime: true);
        await Add(Parts.Released, "reimbursement", 13, Version("manual", "none", new { }), oneTime: true);
        await Add(Parts.Loan, "deduction", 22, Version("manual", "none", new { }), oneTime: true);
        await Add(Parts.NoticeRecovery, "deduction", 23, Version("manual", "none", new { }), oneTime: true);
        await Add(Parts.LeaverLoan, "deduction", 24, Version("manual", "none", new { }), oneTime: true);

        var order = 1;
        Structure = await Pay.StructureAsync(from, [.. recurring.Select(c => (c.Value.Id, order++, c.Key switch
        {
            Parts.Fuel => (decimal?)TestRules.FuelFixed,
            Parts.Welfare => TestRules.WelfareFixed,
            _ => null,
        }, c.Key == Parts.House ? (decimal?)TestRules.HousePercent : null))]);
    }

    private async Task RulesAsync()
    {
        // The TEST tax table: a second version from the second tax year, with another top rate.
        var firstYear = new DateOnly(YearScript.TaxYear(YearScript.First), 7, 1);
        await TableAsync("test.year_slab", "slab", RulesFrom, firstYear.AddYears(1),
            (0m, TestRules.TaxFree, 0m, 0m), (TestRules.TaxFree, TestRules.TaxMiddle, 0m, TestRules.TaxMiddleRate), (TestRules.TaxMiddle, null, TestRules.TaxTopFixed, TestRules.TopRate(firstYear.Year)));
        await TableAsync("test.year_slab", "slab", firstYear.AddYears(1), null,
            (0m, TestRules.TaxFree, 0m, 0m), (TestRules.TaxFree, TestRules.TaxMiddle, 0m, TestRules.TaxMiddleRate), (TestRules.TaxMiddle, null, TestRules.TaxTopFixed, TestRules.TopRate(firstYear.Year + 1)));
        await TableAsync("test.year_spot", "rate", RulesFrom, null, (null, null, null, TestRules.SeparateRate));
        await AssignedAsync("tax_rule", new
        {
            taxYearStartMonth = 7, tableDate = "tax_year_start", slabTable = "test.year_slab", @base = new { include = new[] { "taxable" } }, projection = "remaining_months_equal",
            credits = Array.Empty<object>(), surcharge = new { method = "none" }, minimumTax = new { method = "none" }, rounding = new { unit = 1, mode = "half_up" },
            refundsInMonth = false, refundAtTrueUp = true,
            irregularPayments = new
            {
                kinds = new object[] { new { kind = "test_award", treatment = "averaged" }, new { kind = "test_spot", treatment = "separate_rate", rateTable = "test.year_spot" } },
                arrearsOfEarlierYear = new { treatment = "in_month" },
            },
        }, Everybody, "test_tax_rule");

        await TableAsync("test.year_fund", "rate", RulesFrom, null, (null, null, null, TestRules.FundRate));
        await TableAsync("test.year_social_ee", "rate", RulesFrom, null, (null, null, null, TestRules.SocialEmployee));
        await TableAsync("test.year_social_er", "rate", RulesFrom, null, (null, null, null, TestRules.SocialEmployer));
        await TableAsync("test.year_social_top", "ceiling", RulesFrom, null, (null, null, TestRules.SocialCeiling, null));
        await SchemeAsync(FundScheme, "provident_fund", "test.year_fund", "test.year_fund", Parts.FundEmployee, Parts.FundEmployer, new { method = "none" }, 0.01m, "this_month"); // G7 (R-3767): a difference of an earlier month counts in the month it is paid
        await SchemeAsync("test_social", "statutory", "test.year_social_ee", "test.year_social_er", Parts.SocialEmployee, Parts.SocialEmployer, new { method = "table", table = "test.year_social_top", proRata = "none" }, 1m, "not_counted"); // and here it does not count at all

        // Saturday and Sunday are off; leave; notice; settlement; gratuity.
        await AssignedAsync("shift", new { weeklyOffKind = "fixed", offDays = new[] { 6, 7 } }, Everybody);
        await LeaveTypeAsync("ANNUAL", paid: true);
        await LeaveTypeAsync("CASUAL", paid: true);
        await LeaveTypeAsync("LWP", paid: false);
        await AssignedAsync("leave", new
        {
            types = new object[]
            {
                new
                {
                    leaveType = "ANNUAL", entitlement = new { model = "monthly_accrual", quantity = TestRules.AnnualPerMonth, proRata = "days" },
                    carryForward = new { cap = TestRules.CarryCap, expiryMonths = TestRules.CarryMonths }, encashment = new { cap = TestRules.PayOutCap, rateBasis = "basic" },
                },
                new { leaveType = "CASUAL", entitlement = new { model = "fixed_yearly", quantity = TestRules.CasualPerYear, proRata = "months_started" } },
                new { leaveType = "LWP", entitlement = new { model = "manual" } },
            },
        }, Everybody);
        await AssignedAsync("notice_period", new { bands = new[] { new { serviceMonthsFrom = 0, days = TestRules.NoticeDays } } }, Everybody);
        await AssignedAsync("gratuity", new
        {
            entitlement = new { method = "service", minimumServiceMonths = 12, excludedSeparationKinds = Array.Empty<string>() }, service = new { partYear = "whole_years" },
            wage = new { source = "compensation", include = new[] { "test_wage" } }, amount = new { method = "formula", formula = "$wage" }, cap = new { method = "none" },
            rounding = new { unit = 1, mode = "half_up" },
        }, Everybody);
        await AssignedAsync("final_settlement", new
        {
            components = new Dictionary<string, string>
            {
                ["gratuity"] = Components[Parts.Gratuity].Code, ["leave_encashment"] = Components[Parts.LeaverLeave].Code, ["notice_recovery"] = Components[Parts.NoticeRecovery].Code,
                ["loan_recovery"] = Components[Parts.LeaverLoan].Code,
            },
            wage = new { include = new[] { "test_wage" } },
            notice = new { byKind = new Dictionary<string, string> { ["resignation"] = "recover" }, formula = "$wage / 30 * $days" },
            leaveEncashment = new { formula = "$wage / 30 * $units" },
            rounding = new { unit = 1, mode = "half_up" },
        }, Everybody);

        // The clock: only the unit of the person who punches.
        var clockUnit = (Guid)(await _h.RowAsync("org.org_units", Company, null, Ct))["id"]!;
        ClockUnit = clockUnit;
        await AssignedAsync("attendance", new
        {
            lateGraceMinutes = 10, earlyGraceMinutes = 10, absentBelowMinutes = 240, breakMode = "fixed", breakMinutes = 60, roundingMode = "none", shiftWindowMinutes = 240,
            weeklyOffWork = "record", holidayWork = "record", latePenalty = new { allowedPerMonth = TestRules.LateDaysFree, action = "pay_deduction" },
            overtime = new { working = new { multiplier = TestRules.OvertimeTimes, approval = "post", minimumMinutes = 30, countBeforeShift = false, compensation = "pay" } },
        }, [new { attribute = "unit", @operator = "in", values = new[] { clockUnit } }]);
        _shift = await CreatedAsync("/api/hrm/shifts", new
        {
            companyId = Company, code = PayRunRig.Code("S"), nameI18n = new { en = "Day shift", ur = "دن کی شفٹ" }, shiftType = "fixed", startTime = "09:00", endTime = "18:00", crossesMidnight = false, minFullDayMinutes = 420,
        });

        // Loans and advances.
        foreach (var (type, method, kind) in new[] { ("flat", "flat", "loan"), ("reducing", "reducing", "loan"), ("plain", "none", "loan"), ("advance", "none", "advance") })
        {
            var parameters = new Dictionary<string, object?>
            {
                ["maxAmountBasis"] = "salary_multiple", ["salaryMultiple"] = 3, ["interestMethod"] = method, ["maxInstallments"] = 24, ["maxSkips"] = 2, ["allowEarlySettlement"] = true,
            };
            if (method != "none")
            {
                parameters["annualInterestPercent"] = TestRules.LoanInterestPercent;
            }

            var (policy, _) = await _h.ActivePolicyAsync(Hr, Company, "loan", parameters, RulesFrom, Ct);
            LoanTypes[type] = await CreatedAsync("/api/hrm/loan-types", new
            {
                companyId = Company, code = "YEAR-" + type.ToUpperInvariant(), nameI18n = new { en = "TEST " + type, ur = "ٹیسٹ قرض" }, kind, policyId = policy, deductionComponentId = Components[Parts.Loan].Id,
            });
        }

        ExpenseCategory = await CreatedAsync("/api/hrm/expense-categories", new
        {
            companyId = Company, code = "TRAVEL", nameI18n = new { en = "TEST travel", ur = "ٹیسٹ سفر" }, requiresReceipt = false, reimbursementComponentId = Components[Parts.Claim].Id, kind = "general",
            flagsBlockSubmit = false, isActive = true,
        });

        foreach (var withSalary in new[] { true, false })
        {
            MedicalPlans[withSalary] = await CreatedAsync("/api/hrm/comp/benefit-plans", new
            {
                companyId = Company, code = withSalary ? "YEAR-OPD" : "YEAR-HOSPITAL", name = new { en = "TEST medical", ur = "ٹیسٹ طبی" }, kind = "medical", eligibilityRule = new { conditions = Array.Empty<object>() },
                coverage = withSalary ? (object)new { yearlyLimit = TestRules.MedicalYearLimit, limitYearStartMonth = TestRules.MedicalYearStartMonth } : new { },
                claimsPaidVia = withSalary ? "payroll" : "payment_run", claimComponentId = Components[Parts.Medical].Id,
            }, SecondHr);
        }

        var (bonus, _) = await _h.ActivePolicyAsync(Hr, Company, "bonus", new
        {
            bonusKind = "annual", componentCode = Components[Parts.Spot].Code, basis = "percent_of_component", percent = TestRules.BonusRunPercent, basisComponentCode = Components[Parts.Basic].Code, runKind = "off_cycle",
        }, RulesFrom, Ct);
        BonusPolicy = bonus;
        var set = await _h.ActivateSetAsync(Hr, Company, "bonus", RulesFrom, Ct, (bonus, 1, [new { attribute = "unit", @operator = "in", values = new[] { BonusUnit } }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);

        await TableAsync("test.year_company_fund", "rate", RulesFrom, null, (null, null, null, TestRules.CompanyFundRate));
        await _h.ActivePolicyAsync(Hr, Company, "company_fund", new
        {
            baseKinds = new[] { "test_profit" }, tableDate = "period_end", rateTable = "test.year_company_fund", rounding = new { unit = 1, mode = "half_up" },
        }, RulesFrom, Ct, CompanyFund);
    }

    public Guid ClockUnit { get; private set; }

    private async Task PaymentsSetUpAsync()
    {
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
                values ($1, 'YEARBANK', '{"en":"Year Test Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
                """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
            Bank = await AccessHarness.ScalarAsync<Guid>(owner, "select id from ref.banks where code = 'YEARBANK'", Ct);
        }

        CompanyAccount = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into org.company_bank_accounts (id, company_id, bank_code, account_title, account_number, currency_code, salary_file_format, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'YEARBANK', 'Company salary account', '\x00'::bytea, $3, null, now(), $4, now(), $4, 1)
            """, Ct, CompanyAccount, Company, Currency, BaselineSeed.SystemUserId);
        BankFileTemplate = await TemplateAsync("test_year_bank_file", "bank_file", "hrm.payment_batches", "fixed_width", PaymentRig.TestLayout);

        // The certificate (TEST ONLY layout, no authority's form) and the return template that names it.
        await TemplateAsync("test_year_certificate_doc", "certificate", "hrm.statutory_returns", "pdf",
            "<div><p>TEST certificate {{ certificate.tax_year }}</p><p>Gross {{ figures.gross }}</p><p>Tax {{ figures.tax_deducted }}</p></div>");
        await _h.ExecAsync("""
            insert into hrm.statutory_return_templates (id, company_id, code, name_i18n, kind, authority, file_type, layout, field_sources, source, version_no, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 'test_year_certificate', '{"en":"TEST ONLY template","ur":"صرف ٹیسٹ سانچہ"}', 'certificate', 'TEST AUTHORITY', 'pdf', '{"documentTemplate":"test_year_certificate_doc"}', '{"source":"tax_year_totals"}',
                    'pack', 1, true, now(), $3, now(), $3, 1)
            """, Ct, Guid.CreateVersion7(), Company, BaselineSeed.SystemUserId);
    }

    /// <summary>A document template of the company's own, active at once (what the template service leaves after create and activate).</summary>
    private async Task<Guid> TemplateAsync(string code, string kind, string entity, string format, string body)
    {
        var id = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.templates (id, code, name_i18n, kind, entity_type, company_id, language, source, active_version_id, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, '{"en":"TEST ONLY layout"}', $3, $4, $5, 'en', 'tenant', null, true, now(), $6, now(), $6, 1)
            """, Ct, id, code, kind, entity, Company, BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 1, $3, $4, 'active', now(), $5, now(), $5, 1)
            """, Ct, version, id, body, format, BaselineSeed.SystemUserId);
        await _h.ExecAsync("update doc.templates set active_version_id = $2 where id = $1", Ct, id, version);
        return id;
    }

    private static string Num(decimal d) => d.ToString("0.####", CultureInfo.InvariantCulture);

    private async Task<Guid> AssignedAsync(string type, object parameters, object[] conditions, string? code = null)
    {
        var (policy, _) = await _h.ActivePolicyAsync(Hr, Company, type, parameters, RulesFrom, Ct, code);
        var set = await _h.ActivateSetAsync(Hr, Company, type, RulesFrom, Ct, (policy, 1, conditions));
        Assert.True(set.Status == HttpStatusCode.OK, type + ": " + set.Body);
        return policy;
    }

    private async Task SchemeAsync(string code, string purpose, string employeeRate, string employerRate, string employeePart, string employerPart, object ceiling, decimal unit, string arrears) =>
        await _h.ActivePolicyAsync(Hr, Company, "contribution_scheme", new
        {
            purpose, provincial = false, @base = new { method = "components", include = new[] { "test_base" }, arrears }, ceiling,
            employee = new { method = "rate", rateTable = employeeRate, component = Components[employeePart].Code },
            employer = new { method = "rate", rateTable = employerRate, component = Components[employerPart].Code },
            rounding = new { unit, mode = "half_up" }, registrationNumberRequired = false,
        }, RulesFrom, Ct, code);

    private async Task LeaveTypeAsync(string code, bool paid) =>
        LeaveTypes[code] = await CreatedAsync("/api/hrm/leave-types", new
        {
            companyId = Company, code, nameI18n = new { en = "TEST " + code, ur = "ٹیسٹ رخصت" }, isPaid = paid, counting = "working_days", unit = paid ? "day" : "half_day", requiresDocument = false,
            isCompOff = false, isUnpaidDeduction = !paid,
        });

    /// <summary>A TEST ONLY table version of the company, written whole in one transaction (a version in force takes rows only with itself).</summary>
    private async Task TableAsync(string code, string kind, DateOnly from, DateOnly? to, params (decimal? Lower, decimal? Upper, decimal? Fixed, decimal? Rate)[] rows)
    {
        var id = Guid.CreateVersion7();
        await using var c = await _h.OwnerAsync(null, Ct);
        await using var tx = await c.BeginTransactionAsync(Ct);
        await AccessHarness.ExecAsync(c, """
            insert into hrm.statutory_tables (id, code, company_id, source, kind, description_i18n, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'tenant', $4, '{"en": "TEST ONLY fictional table"}'::jsonb, $5, $6, now(), $1, now(), $1)
            """, Ct, id, code, Company, kind, from, to);
        var seq = 1;
        foreach (var row in rows)
        {
            await AccessHarness.ExecAsync(c, """
                insert into hrm.statutory_table_rows (id, table_id, seq, lower_bound, upper_bound, fixed_amount, rate, attributes, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, '{}'::jsonb, now(), $2, now(), $2)
                """, Ct, Guid.CreateVersion7(), id, seq++, row.Lower, row.Upper, row.Fixed, row.Rate);
        }

        await tx.CommitAsync(Ct);
    }

    // ------------------------------------------------------------------ people

    private async Task<Guid> EmployAsync(DateOnly joining, (Guid OrgUnit, Guid Branch) place, Guid? group, Guid? manager)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        return await CreatedAsync("/api/hrm/employments", new
        {
            personId = person, companyId = Company, employeeType = "permanent", joiningDate = Iso(joining),
            assignment = new { orgUnitId = place.OrgUnit, branchId = place.Branch, title = "Officer", payGroupId = group, managerEmploymentId = manager },
        });
    }

    public async Task HireAsync(Story s)
    {
        var place = (Departments[YearScript.UnitOn(s, s.Joined)], _place.Branch);
        var id = await EmployAsync(s.Joined, place, Pay.Group, _manager);
        var user = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, id);
        await StartAsync(s, id, user);
    }

    /// <summary>Everything an employment needs to be paid: the salary, the accounts, the registrations, what comes from an old system and what an earlier employer paid.</summary>
    private async Task StartAsync(Story s, Guid id, Guid user)
    {
        People[s.Key] = new Hired(s, id, user);
        await SalaryAsync(s, s.Pay[0]);
        object[] changes = [.. Script.AccountsOf(s.Key).Select((a, i) => a.Where == YearScript.Cash
            ? (object)new { action = "add", paymentMode = "cash", splitKind = "remainder", priority = i + 1, validFrom = Iso(s.Joined) }
            : new
            {
                action = "add", paymentMode = "bank_transfer", bankId = Bank, accountTitle = "Salary account " + (i + 1), splitKind = a.Percent is null ? "remainder" : "percent", splitValue = a.Percent,
                priority = i + 1, validFrom = Iso(s.Joined), iban = a.Where,
            })];
        var added = await PostAsync(Hr, $"/api/hrm/employments/{id}/bank-accounts", new { changes, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        if (s.Contributes)
        {
            foreach (var scheme in new[] { FundScheme, "test_social" })
            {
                await CreatedAsync($"/api/hrm/employments/{id}/statutory-registrations", new { scheme, isApplicable = true, validFrom = Iso(s.Joined) });
            }
        }

        if (s.Joined < YearScript.First)
        {
            foreach (var (type, quantity) in new[] { ("ANNUAL", s.Opening.Annual), ("CASUAL", s.Opening.Casual) })
            {
                await CreatedAsync($"/api/hrm/employments/{id}/leave-ledger", new { leaveTypeId = LeaveTypes[type], kind = "opening", quantity, entryDate = Iso(YearScript.First), reason = "Taken over from the old system" });
            }
        }

        if (s.From is null)
        {
            await EarlierEmployerAsync(s);
        }
    }

    /// <summary>What an earlier employer of the tax year paid and deducted, typed by one person and agreed by another.</summary>
    public async Task EarlierEmployerAsync(Story s)
    {
        if (s.Before is { } before)
        {
            var id = People[s.Key].Employment;
            var held = await PostAsync(Asker, $"/api/hrm/employments/{id}/previous-employer-income", new
            {
                action = "add", taxYear = YearScript.TaxYear(s.Joined), employerName = "TEST Earlier employer", taxableIncome = before.Income, taxDeducted = before.Tax,
            }, Ct);
            await ApproveHeldAsync(held, Checker);
        }
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>
    /// One second passes. Between two actions of people the clock always moves: with a standing clock a reopen and the lock after it would carry the same instant, and the order of
    /// their events would be left to chance, which no real clock does.
    /// </summary>
    public void Tick() => _h.Clock.Advance(TimeSpan.FromSeconds(1));

    /// <summary>One action of a person through the API, a second after the one before.</summary>
    public Task<Answer> PostAsync(Guid user, string path, object? body, CancellationToken ct)
    {
        Tick();
        return _h.PostAsync(user, path, body, ct);
    }

    public async Task<Guid> CreatedAsync(string path, object body, Guid? user = null)
    {
        var answer = await PostAsync(user ?? Hr, path, body, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, path + ": " + answer.Status + " " + answer.Body);
        return answer.Json.GetProperty("id").GetGuid();
    }

    /// <summary>A change that may wait for a second person: when it does, the checker approves it.</summary>
    public async Task<JsonElement> ApproveHeldAsync(Answer held, Guid checker)
    {
        if (held.Status is HttpStatusCode.OK or HttpStatusCode.Created)
        {
            return held.Json;
        }

        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var approved = await PostAsync(checker, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "checked" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        return approved.Json;
    }

    /// <summary>Approves every waiting step of a document's request, each by the person it waits for or, for a role's queue, by one of the approvers.</summary>
    public async Task ApproveAsync(Guid document)
    {
        for (var step = 0; step < 6; step++)
        {
            var waiting = await _h.ScalarAsync<string>("""
                select coalesce((select t.id::text || '|' || coalesce(t.assignee_user_id::text, '') from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
                        where i.document_id = $1 and t.status = 'pending' order by t.created_at limit 1), '')
                """, Ct, document);
            if (waiting.Length == 0)
            {
                return;
            }

            var parts = waiting.Split('|');
            Guid[] who = parts[1].Length > 0 ? [Guid.Parse(parts[1])] : [_managerUser, SecondHr, Finance, RunApprover, Checker];
            var refusals = new List<string>();
            foreach (var user in who)
            {
                var approved = await PostAsync(user, $"/api/wf/tasks/{parts[0]}/approve", new { comment = "agreed" }, Ct);
                if (approved.Status == HttpStatusCode.OK)
                {
                    refusals.Clear();
                    break;
                }

                refusals.Add(approved.Body);
            }

            Assert.True(refusals.Count == 0, string.Join(Environment.NewLine, refusals));
        }
    }

    /// <summary>Queues a job as its schedule would and runs the real worker until it is idle; the run succeeded.</summary>
    public async Task JobAsync(string code, object parameters, bool ofCompany = true)
    {
        Tick();
        var run = await _jobs.QueueAsync(code, parameters, company: ofCompany ? Company : null, ct: Ct);
        await _jobs.RunUntilIdleAsync(_worker, Ct);
        var status = await _jobs.StatusAsync(run, Ct);
        Assert.True(status == "succeeded", code + " " + status + Environment.NewLine + string.Join(Environment.NewLine, await _jobs.LogsAsync(run, Ct)));
    }

    /// <summary>Runs whatever waits in the job queue (the payroll lanes an endpoint asked for).</summary>
    public async Task RunQueuedAsync()
    {
        await _jobs.RunUntilIdleAsync(_worker, Ct);
        await PayRunRig.AssertNoFailedLaneAsync(_jobs, Company);
    }

    /// <summary>Delivers every waiting event to the real consumers (retro, journal, notices) and runs the jobs they ask for, until nothing is left.</summary>
    public async Task DispatchAsync()
    {
        for (var pass = 0; pass < 200; pass++)
        {
            await _dispatcher.DispatchOnceAsync(_h.Code, Ct);
            await _jobs.RunUntilIdleAsync(_worker, Ct);
            if (await WaitingEventsAsync() == 0)
            {
                return;
            }
        }

        Assert.Fail("events still wait after 200 passes: " + await _jobs.DumpAsync(Ct));
    }

    private Task<long> WaitingEventsAsync() => _h.ScalarAsync<long>("""
        select (select count(*) from hrm.outbox_messages where published_at is null) + (select count(*) from job.outbox_messages where published_at is null)
        """, Ct);

    public Task<Guid> PeriodAsync(DateOnly month) => _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, Pay.Group, month);

    /// <summary>Rosters and punches of a month for the person of the clock (keyed by HR, then worked out by the real engine), with every overtime claimed and approved.</summary>
    public async Task ClockMonthAsync(Hired person, DateOnly month)
    {
        var days = YearScript.WorkingDays(month, YearScript.MonthEnd(month)).ToList();
        var roster = await CreatedAsync("/api/hrm/rosters", new { companyId = Company, name = "Roster " + Iso(month), orgUnitId = ClockUnit, periodStart = Iso(month), periodEnd = Iso(YearScript.MonthEnd(month)) });
        var changed = await _h.PutAsync(Hr, $"/api/hrm/rosters/{roster}/days", new
        {
            changes = days.Select(d => new { employmentId = person.Employment, workDate = Iso(d), dayType = "working", shiftId = _shift, reason = (string?)null }).ToArray(),
        }, Ct);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        var published = await PostAsync(Hr, $"/api/hrm/rosters/{roster}/publish", new { rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.rosters where id = $1", Ct, roster) }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);

        var (late, overtime) = YearScript.ClockMonth(month);
        var events = days.SelectMany(d => new[] { (Day: d, At: late.Contains(d) ? "09:25" : "09:00", In: true), (Day: d, At: overtime.Contains(d) ? "20:00" : "18:00", In: false) }).Select(p => new
        {
            employmentId = person.Employment, eventAt = LoadGenerator.At(p.Day, p.At), direction = p.In ? "in" : "out", source = "hr_entry", idempotencyKey = $"year:{Iso(p.Day)}:{(p.In ? "in" : "out")}",
        }).ToArray();
        var punched = await PostAsync(Hr, "/api/hrm/attendance/events", new { events }, Ct);
        Assert.True(punched.Status == HttpStatusCode.OK, punched.Body);
        await JobAsync("hrm.attendance_process", new { employment_id = person.Employment, from = Iso(month), to = Iso(YearScript.MonthEnd(month)) });
        foreach (var entry in await _h.ScalarAsync<Guid[]>("select coalesce(array_agg(id order by work_date), '{}') from hrm.overtime_entries where employment_id = $1 and status = 'calculated'", Ct, person.Employment))
        {
            var claim = await PostAsync(person.User, $"/api/hrm/attendance/overtime-entries/{entry}/claim", new { reason = "Month end" }, Ct);
            Assert.True(claim.Status == HttpStatusCode.Accepted, claim.Body);
            var task = await _h.ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' limit 1", Ct, claim.Json.GetProperty("instanceId").GetGuid());
            var approved = await PostAsync(_managerUser, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct);
            Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        }
    }

    /// <summary>The product's pure engine with its registered calculators, for invariant 1b only: a stored snapshot in, the calculation out; nothing is read or written.</summary>
    public async Task<Func<StoredResult, WorkedAgain>> EngineAsync()
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(_fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var source = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, source, Ct);
        _engineScope = _h.App.Services.CreateAsyncScope();
        _engineScope.Value.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, source, licence);
        var calculators = _engineScope.Value.ServiceProvider.GetServices<IStatutoryCalculator>().OrderBy(c => c.Code, StringComparer.Ordinal).ToList();
        var part = Components.ToDictionary(p => p.Value.Id, p => p.Key);
        return r =>
        {
            using var stored = JsonDocument.Parse(r.Snapshot);
            var canonical = PaySnapshotCodec.Unpack(stored);
            var again = PayEngine.Calculate(PaySnapshotCodec.Read(canonical), calculators);
            Assert.True(again.Complete, $"the snapshot of {r.Person} in {r.Month:yyyy-MM} is not complete");
            return new WorkedAgain(PaySnapshotCodec.Hash(canonical).AsSpan().SequenceEqual(r.SnapshotHash), again.Gross, again.Deductions, again.Net, again.EmployerCost,
                again.Facts.GetValueOrDefault("taxable_income_ytd"), again.Facts.GetValueOrDefault("tax_ytd"),
                [.. again.Lines.Select(l => new StoredLine(part.GetValueOrDefault(l.ComponentId, l.Code), l.Kind, l.PeriodStart, l.Amount))]);
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (_engineScope is { } scope)
        {
            await scope.DisposeAsync();
        }

        if (_jobs is not null)
        {
            await _jobs.DisposeAsync();
        }
    }
}
