using System.Net;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Attendance;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.IntegrationTests.Settlements;

/// <summary>
/// A company set up for the final settlement of slice S1.43 through the real API: the S1.30b report organisation (HR with every HR right, a pay group with three calendar years of
/// periods), approvals of pay and employment changes off, the pay components a settlement needs (a fixed basic flagged for the TEST wage, one-time components for each kind of
/// settlement line), a payroll officer who prepares settlements (and may hand over approval tasks), a payroll manager who approves them and a payroll approver for runs.
/// <para><b>Every policy, formula and number here is FICTIONAL and for tests only</b> (flags <c>test_*</c>); none stands for any law, notice rule, leave payout or end-of-service
/// benefit (AS-4, R-002, R-185). The company's dates come from the harness clock in Asia/Karachi.</para>
/// </summary>
internal sealed class SettlementRig
{
    public const string Settlements = "/api/hrm/settlements";
    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");
    private static readonly string[] Permanent = ["permanent"];

    private readonly AccessHarness _h;
    private readonly TenancyFixture _fx;

    private SettlementRig(AccessHarness h, TenancyFixture fx, ReportOrg o)
    {
        _h = h;
        _fx = fx;
        O = o;
    }

    public ReportOrg O { get; }

    public Guid Company => O.Company;

    /// <summary>HR with every HR right and the salary class (sets up pay, policies and calculates runs).</summary>
    public Guid Hr => O.Hr;

    public Guid Admin { get; private set; }

    public Guid Second { get; private set; }

    /// <summary>A payroll officer (baseline role) who may also hand over approval tasks: prepares settlements.</summary>
    public Guid Maker { get; private set; }

    /// <summary>A payroll manager (baseline role): approves settlements and write-offs.</summary>
    public Guid Approver { get; private set; }

    public Dictionary<string, (Guid Id, string Code)> Components { get; } = new(StringComparer.Ordinal);

    public Guid Structure { get; private set; }

    public Guid Bank { get; private set; }

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    /// <summary>The first day of the month before the company's today: the leaver's last period.</summary>
    public DateOnly LastMonth => new DateOnly(Today.Year, Today.Month, 1).AddMonths(-1);

    public static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public static async Task<SettlementRig> CreateAsync(AccessHarness h, TenancyFixture fx)
    {
        var rig = new SettlementRig(h, fx, await ReportOrg.CreateAsync(h, withPolicy: false));
        var documents = await h.ScalarAsync<string[]>("select array_agg(code order by code) from iam.permissions where code like 'doc.%'", Ct);
        await h.AssignAsync(rig.Hr, await h.RoleAsync(Ct, documents, [("*", "all")]), null, rig.Today.AddDays(-1), null, Ct); // the letters' PDFs (S1.24b)
        rig.Admin = await h.UserAsync(Ct, null, "tenant_admin");
        rig.Second = await h.UserAsync(Ct, null, "tenant_admin");
        await rig.SettingAsync("hrm.employment_events.approval_kinds", Array.Empty<string>());
        await rig.SettingAsync("hrm.pay.change_approval", false);
        await rig.SettingAsync("hrm.bank_accounts.requires_approval", false);
        rig.Maker = await h.UserAsync(Ct, null, "payroll_officer");
        await h.AssignAsync(rig.Maker, await h.RoleAsync(Ct, ["wf.workflow_tasks.reassign"], [("*", "all")]), null, rig.Today.AddDays(-1), null, Ct);
        rig.Approver = await h.UserAsync(Ct, null, "payroll_manager");
        var from = rig.Today.AddYears(-10);
        rig.Components["basic"] = await rig.ComponentAsync("earning", 1, new { validFrom = Iso(from), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { test_settlement_wage = true, test_gratuity_wage = true } });
        var order = 2;
        foreach (var (key, kind) in new[] { ("gratuity", "earning"), ("leave", "earning"), ("notice_pay", "earning"), ("bonus", "earning"), ("notice_recovery", "deduction"), ("loan", "deduction"), ("advance", "deduction"), ("asset", "deduction"), ("installment", "deduction"), ("bond", "deduction") })
        {
            rig.Components[key] = await rig.ComponentAsync(kind, order++, new { validFrom = Iso(from), method = "manual", proRataRule = "none", statutoryFlags = new { taxable = true } }, oneTime: true);
        }

        var created = await h.PostAsync(rig.Hr, "/api/hrm/salary-structures", new { companyId = rig.Company, code = Code("S"), nameI18n = new { en = "Settlement structure", ur = "تصفیہ ڈھانچہ" } }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        rig.Structure = created.Json.GetProperty("id").GetGuid();
        var set = await h.PutAsync(rig.Hr, $"/api/hrm/salary-structures/{rig.Structure}", new
        {
            rowVersion = await h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, rig.Structure),
            components = new { validFrom = Iso(from), items = new[] { new { componentId = rig.Components["basic"].Id, evaluationOrder = 1, defaultAmount = (decimal?)null, defaultPercent = (decimal?)null, isMandatory = false } } },
        }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        await using (var owner = await h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
                values ($1, 'PAYBANK', '{"en":"Pay Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
                """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
            rig.Bank = await AccessHarness.ScalarAsync<Guid>(owner, "select id from ref.banks where code = 'PAYBANK'", Ct);
        }

        return rig;
    }

    /// <summary>
    /// The company's leave year begins with <paramref name="month"/>, so the months of a case lie in one leave year on whatever day it runs. Without it a case of the last two months crosses the turn of
    /// the leave year in January and February, and leave of a year that no year end has closed waits, as it must (R-3220). To be called before the first entry of leave.
    /// </summary>
    public Task LeaveYearFromAsync(DateOnly month) => SettingAsync("hrm.leave.year_start_month", month.Month);

    public async Task SettingAsync(string key, object value)
    {
        var held = await _h.PutAsync(Admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = Company, value, reason = "test" }, Ct);
        if (held.Status == HttpStatusCode.OK)
        {
            return;
        }

        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(Second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
    }

    private async Task<(Guid Id, string Code)> ComponentAsync(string kind, int order, object version, bool oneTime = false)
    {
        var code = Code("C");
        var answer = await _h.PostAsync(Hr, "/api/hrm/pay-components", new { companyId = Company, code, nameI18n = new { en = "Component " + code, ur = "جزو " + code }, kind, payslipOrder = order, isRecurring = !oneTime, isOneTimeAllowed = oneTime, version }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        return (answer.Json.GetProperty("id").GetGuid(), code);
    }

    /// <summary>A permanent employment joined on the day, with a user of its own (employee role), paid the basic from joining, with a salary account; under the manager given.</summary>
    public async Task<(Guid Employment, Guid User)> HireAsync(DateOnly joining, decimal basic, Guid? manager = null, string role = "employee")
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var answer = await _h.PostAsync(Hr, "/api/hrm/employments", new
        {
            personId = person, companyId = Company, employeeType = "permanent", joiningDate = Iso(joining),
            assignment = new { orgUnitId = O.Place.OrgUnit, branchId = O.Place.Branch, title = "Officer", payGroupId = O.PayGroup, managerEmploymentId = manager },
        }, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, answer.Body);
        var employment = answer.Json.GetProperty("id").GetGuid();
        var user = await _h.UserAsync(Ct, null, role);
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, employment);
        var paid = await _h.PostAsync(Hr, $"/api/hrm/employments/{employment}/compensation", new
        {
            structureId = Structure, validFrom = Iso(joining), reasonCode = "initial_pay", lines = new[] { new { componentId = Components["basic"].Id, amount = basic } },
        }, Ct);
        Assert.True(paid.Status == HttpStatusCode.Created, paid.Body);
        var change = new { action = "add", paymentMode = "bank_transfer", bankId = Bank, accountTitle = "Salary account", iban = NewIban(), splitKind = "remainder", validFrom = Iso(joining) };
        var added = await _h.PostAsync(Hr, $"/api/hrm/employments/{employment}/bank-accounts", new { changes = new[] { change }, reason = "salary account", duplicates = "review" }, Ct);
        Assert.True(added.Status is HttpStatusCode.OK or HttpStatusCode.Created, added.Body);
        return (employment, user);
    }

    /// <summary>
    /// TEST ONLY <c>final_settlement</c> policy for every permanent employee (fictional): the components of this rig, the wage of components flagged test_settlement_wage, notice
    /// recovered on resignation, paid on termination, one thirtieth of the wage per day; leave one thirtieth of the wage per unit; rounded to 1.
    /// </summary>
    public async Task SettlementPolicyAsync()
    {
        var from = Today.AddYears(-10);
        var parameters = new
        {
            components = new Dictionary<string, string>
            {
                ["gratuity"] = Components["gratuity"].Code, ["leave_encashment"] = Components["leave"].Code, ["notice_pay"] = Components["notice_pay"].Code,
                ["notice_recovery"] = Components["notice_recovery"].Code, ["loan_recovery"] = Components["loan"].Code, ["advance_recovery"] = Components["advance"].Code,
                ["asset_recovery"] = Components["asset"].Code, ["bonus"] = Components["bonus"].Code, ["bond_recovery"] = Components["bond"].Code,
            },
            wage = new { include = new[] { "test_settlement_wage" } },
            notice = new { byKind = new Dictionary<string, string> { ["resignation"] = "recover", ["termination"] = "pay", ["retirement"] = "none" }, formula = "$wage / 30 * $days" },
            leaveEncashment = new { formula = "$wage / 30 * $units" },
            rounding = new { unit = 1, mode = "half_up" },
        };
        var (policy, _) = await _h.ActivePolicyAsync(Hr, Company, "final_settlement", parameters, from, Ct, Code("test_settle_").ToLowerInvariant());
        var set = await _h.ActivateSetAsync(Hr, Company, "final_settlement", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    /// <summary>TEST ONLY <c>gratuity</c> policy (fictional): from 12 months, whole years, one TEST wage per year, no cap; or one that grants none, or nothing to the leaving kinds given.</summary>
    public async Task GratuityPolicyAsync(bool grantsNone = false, params string[] excludedKinds)
    {
        var from = Today.AddYears(-10);
        object parameters = grantsNone
            ? new { entitlement = new { method = "none" } }
            : new
            {
                entitlement = new { method = "service", minimumServiceMonths = 12, excludedSeparationKinds = excludedKinds },
                service = new { partYear = "whole_years" },
                wage = new { source = "compensation", include = new[] { "test_gratuity_wage" } },
                amount = new { method = "formula", formula = "$wage" },
                cap = new { method = "none" },
                rounding = new { unit = 1, mode = "half_up" },
            };
        var (policy, _) = await _h.ActivePolicyAsync(Hr, Company, "gratuity", parameters, from, Ct, Code("test_grat_").ToLowerInvariant());
        var set = await _h.ActivateSetAsync(Hr, Company, "gratuity", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = Permanent }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    /// <summary>An accepted separation written as S1.25b's acceptance leaves it; <paramref name="completed"/> also as its completion job leaves it (employment separated on the last day).</summary>
    public async Task<Guid> SeparationAsync(Guid employment, string kind, DateOnly submitted, int noticeDays, DateOnly lastDay, bool completed)
    {
        var id = Guid.CreateVersion7();
        var full = submitted.AddDays(noticeDays);
        int? shortfall = lastDay < full ? full.DayNumber - lastDay.DayNumber : null;
        await _h.ExecAsync("""
            insert into hrm.separations (id, company_id, employment_id, kind, submitted_on, notice_period_days, requested_last_day, last_working_day, notice_shortfall_days, status, accepted_at,
                                         completed_at, created_at, created_by, updated_at, updated_by, row_version)
            select $1, company_id, id, $2, $3, $4, $5, $5, $6, $7, now(), case when $7 = 'completed' then now() end, now(), $8, now(), $8, 1 from hrm.employments where id = $9
            """, Ct, id, kind, submitted, noticeDays, lastDay, shortfall, completed ? "completed" : "accepted", BaselineSeed.SystemUserId, employment);
        if (completed)
        {
            await _h.ExecAsync("update hrm.employments set separation_date = $1 where id = $2", Ct, lastDay, employment);
        }

        return id;
    }

    /// <summary>An active loan or advance paid out, with its installments still to come (written as S1.41's services leave them).</summary>
    public async Task<Guid> LoanAsync(Guid employment, decimal principal, string kind = "loan")
    {
        var type = Guid.CreateVersion7();
        var loan = Guid.CreateVersion7();
        var future = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date > $2 order by start_date limit 1", Ct, O.PayGroup, Today);
        await _h.ExecAsync("""
            insert into hrm.loan_types (id, company_id, code, name_i18n, kind, deduction_component_id, is_active, is_deleted, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, '{"en":"TEST loan"}', $4, $5, true, false, now(), $6, now(), $6, 1)
            """, Ct, type, Company, Code("LT"), kind, Components["installment"].Id, BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into hrm.loans (id, company_id, loan_no, employment_id, loan_type_id, principal, currency_code, interest_rate, installments, start_period_id, status, interest_method,
                                   created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, $3, $4, $5, $6, g.currency_code, 0, 2, $7, 'applied', 'none', now(), $8, now(), $8, 1 from hrm.pay_groups g where g.id = $9
            """, Ct, loan, Company, Code("LN-"), employment, type, principal, future, BaselineSeed.SystemUserId, O.PayGroup);
        await _h.ExecAsync("update hrm.loans set status = 'approved' where id = $1", Ct, loan);
        await _h.ExecAsync("update hrm.loans set status = 'active', disbursed_on = $2 where id = $1", Ct, loan, LastMonth.AddDays(-40));
        await _h.ExecAsync("""
            insert into hrm.loan_transactions (id, company_id, loan_id, kind, amount, txn_date, source_type, created_at, created_by)
            values ($1, $2, $3, 'disbursement', $4, $5, 'test', now(), $6)
            """, Ct, Guid.CreateVersion7(), Company, loan, principal, LastMonth.AddDays(-40), BaselineSeed.SystemUserId);
        foreach (var seq in new[] { 1, 2 })
        {
            await _h.ExecAsync("""
                insert into hrm.loan_installments (id, company_id, loan_id, seq, pay_period_id, principal_amount, interest_amount, status, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, $3, $4, (select id from hrm.pay_periods where pay_group_id = $7 and start_date > $8 order by start_date offset $4 - 1 limit 1), $5, 0, 'scheduled', now(), $6, now(), $6, 1)
                """, Ct, Guid.CreateVersion7(), Company, loan, seq, principal / 2m, BaselineSeed.SystemUserId, O.PayGroup, Today);
        }

        return loan;
    }

    /// <summary>A draft expense claim the leaver never submitted (written as S1.42 leaves a draft).</summary>
    public async Task<Guid> DraftClaimAsync(Guid employment)
    {
        var claim = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into hrm.expense_claims (id, company_id, claim_no, employment_id, currency_code, total_amount, reimburse_via, status, payment_status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, $3, $4, g.currency_code, 0, 'payroll', 'draft', 'none', now(), $5, now(), $5, 1 from hrm.pay_groups g where g.id = $6
            """, Ct, claim, Company, Code("EC-"), employment, BaselineSeed.SystemUserId, O.PayGroup);
        return claim;
    }

    public async Task<Guid> OpenAsync(Guid separation, Guid? user = null)
    {
        var opened = await _h.PostAsync(user ?? Maker, Settlements, new { separationId = separation }, Ct);
        Assert.True(opened.Status == HttpStatusCode.Created, opened.Body);
        return opened.Json.GetProperty("id").GetGuid();
    }

    public async Task<JsonElement> DetailAsync(Guid id, Guid? user = null)
    {
        var detail = await _h.GetAsync(user ?? Maker, $"{Settlements}/{id}", Ct);
        Assert.True(detail.Status == HttpStatusCode.OK, detail.Body);
        return detail.Json;
    }

    public async Task<JsonElement> CalculateAsync(Guid id)
    {
        var done = await _h.PostAsync(Maker, $"{Settlements}/{id}/calculate", new { }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        return done.Json;
    }

    public Task<Answer> ResolveAsync(Guid id, Guid item, string resolution, string? reason = null, Guid? to = null, Guid? user = null) =>
        _h.PostAsync(user ?? Maker, $"{Settlements}/{id}/items/{item}/resolve", new { resolution, reason, toUserId = to }, Ct);

    public static Guid Item(JsonElement detail, string source, int nth = 0) =>
        detail.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("source").GetString() == source).ElementAt(nth).GetProperty("id").GetGuid();

    public static JsonElement Line(JsonElement detail, string kind) => detail.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("kind").GetString() == kind);

    /// <summary>The pending task of a request of the document type about the document, decided by the user.</summary>
    public async Task<Answer> DecideAsync(string documentType, Guid document, Guid user, string action = "approve")
    {
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id
            where i.document_type = $1 and i.document_id = $2 and t.status = 'pending' order by t.created_at desc limit 1
            """, Ct, documentType, document);
        return await _h.PostAsync(user, $"/api/wf/tasks/{task}/{action}", new { comment = "TEST decision", reason = "TEST decision" }, Ct);
    }

    /// <summary>The settlement's run calculated by HR through the real job (the run's period locks for it, FR-XM-26).</summary>
    public async Task CalculateRunAsync(Guid run)
    {
        var asked = await _h.PostAsync(Hr, $"/api/hrm/pay-runs/{run}/calculate", new { acceptOpenItems = true }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await using var jobs = await JobRig.ForExistingAsync(_fx, _h.Code, _h.Clock, Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        Assert.Equal("calculated", await _h.ScalarAsync<string>("select status from hrm.pay_runs where id = $1", Ct, run));
    }

    /// <summary>The events and jobs that wait, handled by the real worker.</summary>
    public async Task RunJobsAsync()
    {
        await using var jobs = await JobRig.ForExistingAsync(_fx, _h.Code, _h.Clock, Ct);
        await jobs.Provider().GetRequiredService<Erp.Kernel.Infrastructure.Jobs.EventDispatcher>().DrainAsync(_h.Code, Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
    }

    /// <summary>The run cancelled before its lock and the attendance it locked opened again, as the approved request of S1.31 does it.</summary>
    public Task<PeriodLockResult> ReopenAsync(Guid payPeriod, Guid run) => InCustomerScopeAsync(async sp =>
    {
        var db = sp.GetRequiredService<Erp.Hrm.Infrastructure.Generated.HrmDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(Ct);
        Assert.True(await sp.GetRequiredService<Erp.Hrm.Infrastructure.Attendance.IPayRunStates>().CancelBeforeLockAsync(db, run, "TEST", Hr, _h.Clock.UtcNow, Ct));
        var answer = await sp.GetRequiredService<IAttendancePeriodLock>().ReopenAsync(payPeriod, "TEST", new PeriodReopenApproval(Hr, Approver, null), Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(tx), Ct);
        await tx.CommitAsync(Ct);
        return answer;
    });

    /// <summary>The regular run of a month calculated by the real job, then finalized by SQL as the lock leaves it (what the liability accrual asks of a period); the period's id.</summary>
    public async Task<Guid> RegularMonthAsync(DateOnly start)
    {
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, O.PayGroup, start);
        var created = await _h.PostAsync(Hr, "/api/hrm/pay-runs", new { payGroupId = O.PayGroup, payPeriodId = period }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var run = created.Json.GetProperty("id").GetGuid();
        await CalculateRunAsync(run);
        await _h.ExecAsync("update hrm.pay_runs set status = 'locked', stage_log = stage_log || jsonb_build_array(jsonb_build_object('stage', 'locked', 'at', now(), 'by', created_by)) where id = $1", Ct, run);
        await _h.ExecAsync("update hrm.pay_run_employees set run_status = 'locked' where pay_run_id = $1 and status <> 'excluded'", Ct, run);
        return period;
    }

    /// <summary>The liabilities of a period set aside through the API (S1.44b).</summary>
    public async Task AccrueAsync(Guid period)
    {
        var done = await _h.PostAsync(Hr, "/api/hrm/liabilities/accrue", new { payPeriodId = period }, Ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
    }

    /// <summary>An employee's rows of a kind as "movement:balance:currency", oldest first.</summary>
    public Task<string> LiabilityAsync(Guid employment, string kind) => _h.ScalarAsync<string>("""
        select coalesce(string_agg(a.movement::numeric(19,0) || ':' || a.balance::numeric(19,0) || ':' || trim(a.currency_code), ',' order by p.end_date, a.seq), '')
        from hrm.liability_accruals a join hrm.pay_periods p on p.id = a.pay_period_id where a.employment_id = $1 and a.kind = $2
        """, Ct, employment, kind);

    /// <summary>The settlement's run calculated again with fresh snapshots (the answer is returned; the jobs run only when it was accepted).</summary>
    public async Task<Answer> RecalculateRunAsync(Guid run)
    {
        var asked = await _h.PostAsync(Hr, $"/api/hrm/pay-runs/{run}/recalculate", new { freshSnapshot = true, acceptOpenItems = true }, Ct);
        if (asked.Status == HttpStatusCode.Accepted)
        {
            await using var jobs = await JobRig.ForExistingAsync(_fx, _h.Code, _h.Clock, Ct);
            await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        }

        return asked;
    }

    /// <summary>Validated and sent for review by HR, approved by a payroll approver (who prepared nothing), then locked after the company's go-live.</summary>
    public async Task<Answer> LockRunAsync(Guid run)
    {
        var validated = await _h.PostAsync(Hr, $"/api/hrm/pay-runs/{run}/validate", null, Ct);
        Assert.True(validated.Status == HttpStatusCode.OK && validated.Json.GetProperty("passed").GetBoolean(), validated.Body);
        var runApprover = await _h.UserAsync(Ct, null, "payroll_approver"); // before the review: without one the step falls back to the payroll managers (S1.38a)
        var reviewed = await _h.PostAsync(Hr, $"/api/hrm/pay-runs/{run}/review", new { }, Ct);
        Assert.True(reviewed.Status == HttpStatusCode.Accepted, reviewed.Body);
        var decided = await DecideAsync("hrm.pay_run", run, runApprover);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        var live = await _h.PostAsync(Admin, "/api/cfg/readiness/hrm/go-live", new { companyId = Company, overrideReason = "test company, not fully set up" }, Ct);
        Assert.True(live.Status == HttpStatusCode.OK || live.Body.Contains("errors.setup.already_live", StringComparison.Ordinal), live.Body); // live since the company's first lock
        return await _h.PostAsync(Hr, $"/api/hrm/pay-runs/{run}/lock", null, Ct);
    }

    /// <summary>Runs code in a service scope bound to the harness's customer (the in-process contracts).</summary>
    public async Task<T> InCustomerScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(_fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        return await action(scope.ServiceProvider);
    }

    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var check = 98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97);
        return $"PK{check:00}{bban}";
    }
}
