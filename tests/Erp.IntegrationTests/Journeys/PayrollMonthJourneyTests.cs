using System.Globalization;
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Payments;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Payslips;
using Erp.IntegrationTests.Settlements;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Documents;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents.Templates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.IntegrationTests.Journeys;

/// <summary>
/// Release 1.0 end-to-end journey (e2e plan phase 3, journey 2 chained): one customer, one month of pay with attendance, leave, payslip and bank file, through the real API, the real
/// worker jobs, a real PDF printer and a real PostgreSQL. A line manager and two employees are hired; one employee works rostered days (punched, processed); the other has two days of
/// approved unpaid leave; the month's run is calculated (attendance locks at the calculation), approved by a second person and locked; payslips are made as PDFs the employees open with
/// their own sign-in; one bank file is made whose lines are exactly the employees' net. The expected figures are worked out by hand here. <b>Every number is fictional and for tests
/// only</b> (AS-4); dates are the harness clock's in Asia/Karachi. Covers FR-HRM-ATT-*, FR-HRM-LVE-07, FR-HRM-PAY-10, -22, -23, -28, FR-XM-26 and FR-XM-32.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class PayrollMonthJourneyTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Runs = "/api/hrm/pay-runs";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task J_FR_HRM_ATT_FR_HRM_LVE_07_FR_HRM_PAY_22_FR_HRM_PAY_23_FR_HRM_PAY_28_FR_XM_26_attendance_and_unpaid_leave_reach_the_month_s_pay_then_payslips_and_one_bank_file_agree_with_it()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var from = r.Today.AddDays(-200);
        var permanent = new[] { new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } } };

        // Set-up the customer would do: an attendance policy, an unpaid leave type with its policy, a shift, three people (a line manager and two employees under them).
        var (attendance, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "attendance", ReportOrg.PolicyParameters, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "attendance", from, Ct, (attendance, 1, permanent))).Status);
        var leaveCode = SettlementRig.Code("LWP");
        var type = await _h.PostAsync(r.Hr, "/api/hrm/leave-types", new
        {
            companyId = r.Company, code = leaveCode, nameI18n = new { en = "TEST unpaid", ur = "ٹیسٹ بلا تنخواہ" }, isPaid = false, counting = "working_days", unit = "day",
            requiresDocument = false, isCompOff = false, isUnpaidDeduction = true,
        }, Ct);
        Assert.True(type.Status == HttpStatusCode.Created, type.Body);
        var typeId = type.Json.GetProperty("id").GetGuid();
        var (leavePolicy, _) = await _h.ActivePolicyAsync(r.Hr, r.Company, "leave", new { types = new[] { new { leaveType = leaveCode, entitlement = new { model = "manual" } } } }, from, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.ActivateSetAsync(r.Hr, r.Company, "leave", from, Ct, (leavePolicy, 1, permanent))).Status);
        var shift = await r.O.ShiftAsync("09:00", "17:00");

        var month = r.LastMonth.AddMonths(-1);
        var joined = month.AddYears(-2);
        var (manager, managerUser) = await r.HireAsync(joined, 80_000m, role: "line_manager");
        var (worker, workerUser) = await r.HireAsync(joined, 50_000m, manager);
        var (onLeave, leaveUser) = await r.HireAsync(joined, 40_000m, manager);

        // Attendance: the worker is rostered on the first five weekdays of the month, punches in and out each day, and the days are processed.
        var days = Enumerable.Range(0, DateTime.DaysInMonth(month.Year, month.Month)).Select(i => month.AddDays(i)).Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).ToList();
        var worked = days.Take(5).ToArray();
        await r.O.RosterAsync(worker, shift, worked);
        foreach (var day in worked)
        {
            await r.O.PunchAsync(worker, (ReportOrg.At(day, "09:00"), "in"), (ReportOrg.At(day, "17:00"), "out"));
        }

        await r.O.ProcessAsync(worker, worked[0], worked[^1]);
        var present = await _h.ScalarAsync<long>("select count(*) from hrm.attendance_days where employment_id = $1 and work_date = any($2) and superseded_at is null and result = 'present'", Ct, worker, worked);
        Assert.Equal(5L, present);

        // Leave: the second employee asks for two unpaid working days; the manager (not the employee) approves; the days reach payroll's feed once approved (FR-HRM-LVE-07).
        var leaveDays = days.Skip(7).Take(2).ToArray();
        var asked = await _h.PostAsync(leaveUser, "/api/hrm/leave-requests", new { leaveTypeId = typeId, startDate = SettlementRig.Iso(leaveDays[0]), endDate = SettlementRig.Iso(leaveDays[1]) }, Ct);
        Assert.True(asked.Status is HttpStatusCode.Accepted or HttpStatusCode.Created, asked.Body);
        var request = asked.Json.GetProperty("id").GetGuid();
        var task = await _h.ScalarAsync<Guid>("""
            select t.id from wf.workflow_tasks t where t.instance_id = (select workflow_instance_id from hrm.leave_requests where id = $1) and t.status = 'pending' order by t.created_at desc limit 1
            """, Ct, request);
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(leaveUser, $"/api/wf/tasks/{task}/approve", new { comment = "own" }, Ct)).Status); // FR-XM-32: not one's own request
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(managerUser, $"/api/wf/tasks/{task}/approve", new { comment = "agreed" }, Ct)).Status);

        // The month's run: attendance locks at the calculation (FR-XM-26); the net pay is worked out by hand from the fixed basics.
        var period = await _h.ScalarAsync<Guid>("select id from hrm.pay_periods where pay_group_id = $1 and start_date = $2", Ct, r.O.PayGroup, month);
        var created = await _h.PostAsync(r.Hr, Runs, new { payGroupId = r.O.PayGroup, payPeriodId = period }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        var run = created.Json.GetProperty("id").GetGuid();
        await r.CalculateRunAsync(run);
        Assert.Equal("locked", await _h.ScalarAsync<string>("select status from hrm.attendance_periods where pay_period_id = $1", Ct, period));

        var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
        decimal Net(Guid e) => _h.ScalarAsync<decimal>("select net from hrm.pay_results where pay_run_id = $1 and employment_id = $2", Ct, run, e).GetAwaiter().GetResult();
        Assert.Equal(80_000m, Net(manager));
        Assert.Equal(50_000m, Net(worker)); // present days are not deducted; days with no roster are not "absent" without an absent-day rule
        var expectedLeave = decimal.Round(40_000m * (daysInMonth - 2) / daysInMonth, 4, MidpointRounding.AwayFromZero); // two unpaid days out of the calendar month
        Assert.Equal(expectedLeave, Net(onLeave));

        // Review and lock by a second person (FR-XM-32).
        var locked = await r.LockRunAsync(run);
        Assert.True(locked.Status == HttpStatusCode.OK, locked.Body);
        var total = Net(manager) + Net(worker) + Net(onLeave);

        // Payslips: made by a payslip officer through the real printing job; each employee opens their own as a PDF with the net on it; nobody opens another's.
        var officer = await _h.UserAsync(Ct);
        await _h.AssignAsync(officer, await _h.RoleAsync(Ct, PayslipRig.OfficerRights, [("*", "all")], [("*", "class:salary", "editable")]), null, r.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(officer, $"{Runs}/{run}/payslips", new { }, Ct)).Status);
        await using (var jobs = await Jobs.JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct))
        {
            await jobs.RunUntilIdleAsync(jobs.Worker(extra: s =>
            {
                DocumentTestServices.Register(s, _h.FilesRoot);
                s.RemoveAll<PdfRendererOptions>();
                s.AddSingleton(new PdfRendererOptions(null, NoSandbox: true, TimeoutSeconds: 90, Parallel: 2));
            }), Ct);
        }

        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.payslips where pay_run_id = $1 and status = 'generated'", Ct, run));
        foreach (var (employment, user) in new[] { (worker, workerUser), (onLeave, leaveUser) })
        {
            var slip = await _h.ScalarAsync<Guid>("select id from hrm.payslips where employment_id = $1 and pay_run_id = $2 and status = 'generated'", Ct, employment, run);
            using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
            using var response = await client.GetAsync(new Uri($"/api/hrm/payslips/{slip}/file", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var (exit, text) = await PayslipRig.ReadAsync(await response.Content.ReadAsByteArrayAsync(Ct), null);
            Assert.Equal(0, exit);
            Assert.Contains(Net(employment).ToString("N2", CultureInfo.InvariantCulture), text, StringComparison.Ordinal);
            var other = await _h.ScalarAsync<Guid>("select id from hrm.payslips where employment_id = $1 and pay_run_id = $2 and status = 'generated'", Ct, employment == worker ? onLeave : worker, run);
            using var denied = await client.GetAsync(new Uri($"/api/hrm/payslips/{other}/file", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode); // somebody else's payslip is "not found", never "forbidden"
        }

        // Bank file: one TEST layout; its lines are exactly the three nets, once each, and the batches add up to the run's net (FR-HRM-PAY-22, -23).
        await using (var owner = await _h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                insert into org.company_bank_accounts (id, company_id, bank_code, account_title, account_number, currency_code, salary_file_format, created_at, created_by, updated_at, updated_by, row_version)
                values ($1, $2, 'PAYBANK', 'Company salary account', '\x00'::bytea, (select base_currency_code from org.companies where id = $2), null, now(), $3, now(), $3, 1)
                """, Ct, Guid.CreateVersion7(), r.Company, BaselineSeed.SystemUserId);
        }

        var account = await _h.ScalarAsync<Guid>("select id from org.company_bank_accounts where company_id = $1 order by created_at desc limit 1", Ct, r.Company);
        var template = Guid.CreateVersion7();
        var version = Guid.CreateVersion7();
        await _h.ExecAsync("""
            insert into doc.templates (id, code, name_i18n, kind, entity_type, company_id, language, source, active_version_id, is_active, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, '{"en":"Test layout"}', 'bank_file', 'hrm.payment_batches', $3, 'en', 'tenant', null, true, now(), $4, now(), $4, 1)
            """, Ct, template, "test_layout_" + Guid.NewGuid().ToString("N")[..6], r.Company, BaselineSeed.SystemUserId);
        await _h.ExecAsync("""
            insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, 1, $3, 'fixed_width', 'active', now(), $4, now(), $4, 1)
            """, Ct, version, template, PaymentRig.TestLayout, BaselineSeed.SystemUserId);
        await _h.ExecAsync("update doc.templates set active_version_id = $2 where id = $1", Ct, template, version);
        var payer = await _h.UserAsync(Ct);
        string[] rights =
        [
            "hrm.payment_batches.read", "hrm.payment_lines.read", "hrm.payment_batches.create", "hrm.pay.bankfile.download", "hrm.pay_runs.read", "hrm.pay.results.read", "hrm.employments.read",
            "doc.generated_documents.create", "doc.templates.generate_salary", "doc.templates.read",
        ];
        await _h.AssignAsync(payer, await _h.RoleAsync(Ct, rights, [("*", "all")], [("*", "class:salary", "editable")]), null, r.Today.AddDays(-1), null, Ct);
        var made = await _h.PostAsync(payer, $"{Runs}/{run}/payment-batches", new { companyBankAccountId = account, templateId = template }, Ct);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);
        var batch = made.Json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("mode").GetString() == "bank_transfer").GetProperty("id").GetGuid();
        Assert.Equal(total, await _h.ScalarAsync<decimal>("select coalesce(sum(amount), 0) from hrm.payment_lines where batch_id = $1", Ct, batch));
        Assert.Equal(3L, await _h.ScalarAsync<long>("select count(*) from hrm.payment_lines where batch_id = $1", Ct, batch));
        var downloaded = await _h.PostAsync(payer, $"/api/hrm/payment-batches/{batch}/download", null, Ct);
        Assert.True(downloaded.Status == HttpStatusCode.OK, downloaded.Body);
        var file = await _h.GetAsync(payer, $"/api/doc/attachments/{downloaded.Json.GetProperty("fileId").GetGuid()}/content", Ct);
        Assert.Equal(HttpStatusCode.OK, file.Status);
        var detail = file.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l[0] == 'D').Select(l => long.Parse(l[^12..], CultureInfo.InvariantCulture)).Order().ToArray();
        Assert.Equal(new[] { Net(manager), Net(worker), Net(onLeave) }.Select(n => (long)(n * 10_000m)).Order().ToArray(), detail);
        Assert.EndsWith("T000003\n", file.Body, StringComparison.Ordinal);
    }
}
