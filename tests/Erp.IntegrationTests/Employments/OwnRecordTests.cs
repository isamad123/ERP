#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Employments;

/// <summary>
/// One's own records (X3, R-3348, R-3352; FR-XM-32, FR-HRM-EMP-03, FR-HRM-ATT-39, FR-HRM-ONB-03, FR-HRM-ONB-13), with the shipped roles: an HR administrator who has two employments, the second in another
/// company and without a sign-in of its own. Every fact of either is entered or approved by somebody else; colleagues' records work as before.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class OwnRecordTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Employments = "/api/hrm/employments";
    private const string Separations = "/api/hrm/separations";
    private const string Own = "errors.hrm.employment.own_entry";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rig(ReportOrg O, ReportOrg Second, Guid Mine, Guid Other, Guid Me, Guid Colleague);

    private async Task<Rig> RigAsync()
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var second = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var (mine, me) = await o.HireAsync("hr_admin");
        var (other, _) = await second.HireAsync();
        await _h.ExecAsync("update hrm.employments set is_primary = false, user_ref = null, person_id = (select person_id from hrm.employments where id = $1) where id = $2", Ct, mine, other);
        var (colleague, _) = await o.HireAsync();

        await NoListAsync(o.Company, second.Company);
        return new Rig(o, second, mine, other, me, colleague);
    }

    /// <summary>No company keeps a list of changes that need an approval: what waits in these tests waits because it is one's own.</summary>
    private async Task NoListAsync(params Guid[] companies)
    {
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        var checker = await _h.UserAsync(Ct, null, "tenant_admin");
        foreach (var company in companies)
        {
            var held = await _h.PutAsync(admin, "/api/cfg/settings/hrm.employment_events.approval_kinds", new { layer = "company", scopeId = company, value = Array.Empty<string>(), reason = "test" }, Ct);
            Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(checker, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        }
    }

    private Task<long> VersionAsync(Guid employment) => _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, employment);

    private async Task<Guid> TaskAsync(Guid document) => await _h.ScalarAsync<Guid>("""
        select t.id from wf.workflow_tasks t join wf.workflow_instances i on i.id = t.instance_id where i.document_id = $1 and t.status = 'pending' order by t.created_at desc limit 1
        """, Ct, document);

    private static string Iso(DateOnly d) => ReportOrg.Iso(d);

    private static string? Title(Answer a) => a.Text("title");

    [Fact]
    public async Task X3_FR_XM_32_FR_HRM_EMP_03_every_change_of_an_employment_of_one_s_own_waits_for_somebody_else_whatever_the_company_lists()
    {
        var r = await RigAsync();
        var today = r.O.Today;
        var changes = new (string Kind, string Reason, object? Assignment, object? Employment)[]
        {
            ("promotion", "merit", new { title = "Head of everything" }, null),
            ("acting", "acting_start", new { title = "Acting head" }, null),
            ("data_correction", "entry_error", null, new { serviceStartDate = Iso(today.AddDays(-900)) }),
            ("data_correction", "entry_error", null, new { employeeType = "contract" }),
        };

        // The same change of a colleague is in force at once.
        var plain = await _h.PostAsync(r.Me, $"{Employments}/{r.Colleague}/events", new { kind = "promotion", reasonCode = "merit", effectiveDate = Iso(today), assignment = new { title = "Senior officer" }, rowVersion = await VersionAsync(r.Colleague) }, Ct);
        Assert.True(plain.Status == HttpStatusCode.Created, plain.Body);
        Assert.Equal("effective", await _h.ScalarAsync<string>("select status from hrm.employment_events where employment_id = $1 and kind = 'promotion'", Ct, r.Colleague));

        foreach (var employment in new[] { r.Mine, r.Other })
        {
            foreach (var (kind, reason, assignment, facts) in changes)
            {
                var asked = await _h.PostAsync(r.Me, $"{Employments}/{employment}/events", new { kind, reasonCode = reason, effectiveDate = Iso(today), assignment, employment = facts, rowVersion = await VersionAsync(employment) }, Ct);
                Assert.True(asked.Status == HttpStatusCode.Accepted, kind + ": " + asked.Body);
                var id = await _h.ScalarAsync<Guid>("select id from hrm.employment_events where employment_id = $1 and status = 'pending_approval'", Ct, employment);
                Assert.NotEqual(Guid.Empty, id);

                // The person never decides it; another HR administrator does, and may refuse it.
                var task = await TaskAsync(id);
                Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.Me, $"/api/wf/tasks/{task}/approve", new { comment = "mine" }, Ct)).Status);
                Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.O.Approver, $"/api/wf/tasks/{task}/reject", new { comment = "no", reason = "no" }, Ct)).Status);
            }
        }

        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from hrm.employments where id = any($1) and (employee_type <> 'permanent' or service_start_date is distinct from joining_date)", Ct, new[] { r.Mine, r.Other }));
    }

    [Fact]
    public async Task X3_FR_XM_32_a_hire_a_contract_a_probation_and_a_registration_of_one_s_own_are_entered_by_somebody_else()
    {
        var r = await RigAsync();
        var today = r.O.Today;
        var person = await _h.ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", Ct, r.Mine);
        var third = await ReportOrg.CreateAsync(_h, withPolicy: false);
        var hire = new
        {
            personId = person, companyId = third.Company, employeeType = "consultant", joiningDate = Iso(today), concurrent = true,
            assignment = new { orgUnitId = third.Place.OrgUnit, branchId = third.Place.Branch, title = "Adviser" },
        };
        var hired = await _h.PostAsync(r.Me, Employments, hire, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, Own), (hired.Status, Title(hired)));

        foreach (var employment in new[] { r.Mine, r.Other })
        {
            foreach (var (path, body) in new (string, object)[]
            {
                ("contracts", new { startDate = Iso(today), endDate = Iso(today.AddDays(365)) }),
                ("probation/confirm", new { rowVersion = await VersionAsync(employment) }),
                ("probation/extend", new { extendedTo = Iso(today.AddDays(60)), rowVersion = 1 }),
                ("statutory-registrations", new { scheme = "eobi", isApplicable = false, exemptionReason = "test" }),
            })
            {
                var refused = await _h.PostAsync(r.Me, $"{Employments}/{employment}/{path}", body, Ct);
                Assert.True((HttpStatusCode.Forbidden, Own) == (refused.Status, Title(refused)), path + ": " + refused.Body);
            }

            // Somebody else enters them; the person neither changes nor removes the registration.
            Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.O.Approver, $"{Employments}/{employment}/contracts", new { startDate = Iso(today), endDate = Iso(today.AddDays(365)) }, Ct)).Status);
            var made = await _h.PostAsync(r.O.Approver, $"{Employments}/{employment}/statutory-registrations", new { scheme = "eobi", isApplicable = true, registrationNo = Random.Shared.NextInt64(1_000_000_000, 9_999_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture) }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            var registration = await _h.ScalarAsync<Guid>("select id from hrm.employment_statutory_registrations where employment_id = $1", Ct, employment);
            var changed = await _h.PutAsync(r.Me, $"/api/hrm/statutory-registrations/{registration}", new { effectiveFrom = Iso(today), isApplicable = false, exemptionReason = "test", rowVersion = 1 }, Ct);
            Assert.Equal((HttpStatusCode.Forbidden, Own), (changed.Status, Title(changed)));
            var removed = await _h.DeleteAsync(r.Me, $"/api/hrm/statutory-registrations/{registration}?rowVersion=1", Ct);
            Assert.Equal((HttpStatusCode.Forbidden, Own), (removed.Status, Title(removed)));
            Assert.Equal(HttpStatusCode.NoContent, (await _h.DeleteAsync(r.O.Approver, $"/api/hrm/statutory-registrations/{registration}?rowVersion=1", Ct)).Status);
        }
    }

    [Fact]
    public async Task X3_FR_XM_32_FR_HRM_EMP_13_the_main_employment_of_one_s_own_and_a_transfer_wait_for_somebody_else_also_where_no_approval_is_set()
    {
        var r = await RigAsync();
        var asked = await _h.PostAsync(r.Me, $"{Employments}/{r.Other}/primary", new { reason = "test" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        Assert.False(await _h.ScalarAsync<bool>("select is_primary from hrm.employments where id = $1", Ct, r.Other));
        var request = asked.Json.GetProperty("requestId").GetGuid();
        Assert.NotEqual(HttpStatusCode.OK, (await _h.PostAsync(r.Me, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine" }, Ct)).Status);
        var twin = await _h.UserAsync(Ct, null, "hr_admin"); // the sign-in of the other employment did not ask and does not approve either: the kernel knows the person (X4, R-3890)
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, r.Other, twin);
        var byTwin = await _h.PostAsync(twin, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "mine too" }, Ct);
        Assert.True(byTwin.Status == HttpStatusCode.Forbidden && byTwin.Body.Contains("errors.maker_checker.own_request", StringComparison.Ordinal), byTwin.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.O.Approver, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "agreed" }, Ct)).Status);
        Assert.True(await _h.ScalarAsync<bool>("select is_primary from hrm.employments where id = $1", Ct, r.Other));

        var third = await ReportOrg.CreateAsync(_h, withPolicy: false);
        await NoListAsync(third.Company);
        var moved = await _h.PostAsync(r.Me, $"{Employments}/{r.Mine}/transfer", new
        {
            toCompanyId = third.Company, effectiveDate = Iso(r.O.Today.AddDays(3)), assignment = new { orgUnitId = third.Place.OrgUnit, branchId = third.Place.Branch, title = "Analyst" }, rowVersion = await VersionAsync(r.Mine),
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Accepted, moved.Body);
        Assert.Equal("active", await _h.ScalarAsync<string>("select status from hrm.employments where id = $1", Ct, r.Mine));

        // The same transfer of a colleague needs nobody else.
        var plain = await _h.PostAsync(r.Me, $"{Employments}/{r.Colleague}/transfer", new
        {
            toCompanyId = third.Company, effectiveDate = Iso(r.O.Today.AddDays(3)), assignment = new { orgUnitId = third.Place.OrgUnit, branchId = third.Place.Branch, title = "Analyst" }, rowVersion = await VersionAsync(r.Colleague),
        }, Ct);
        Assert.True(plain.Status == HttpStatusCode.Created, plain.Body);
    }

    [Fact]
    public async Task X3_R_3903_FR_XM_32_a_change_of_one_s_own_that_nobody_else_may_decide_is_refused_and_says_so()
    {
        // A customer with one HR administrator.
        var one = await AccessHarness.ForTenantAsync(fx, "x3n");
        one.Clock.Reset();
        ReportOrg.AvoidMidnight(one);
        var o = await ReportOrg.CreateAsync(one, withPolicy: false);
        var third = await ReportOrg.CreateAsync(one, withPolicy: false);
        var (mine, me) = await o.HireAsync("hr_admin");
        await one.ExecAsync("delete from iam.user_roles where user_id <> $1 and role_id = (select id from iam.roles where code = 'hr_admin')", Ct, me);
        Task<long> VersionOfAsync() => one.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, mine);

        var change = await one.PostAsync(me, $"{Employments}/{mine}/events", new { kind = "promotion", reasonCode = "merit", effectiveDate = Iso(o.Today), assignment = new { title = "Head of everything" }, rowVersion = await VersionOfAsync() }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.employment.own_nobody_else"), (change.Status, Title(change)));
        var transfer = await one.PostAsync(me, $"{Employments}/{mine}/transfer", new
        {
            toCompanyId = third.Company, effectiveDate = Iso(o.Today.AddDays(3)), assignment = new { orgUnitId = third.Place.OrgUnit, branchId = third.Place.Branch, title = "Analyst" }, rowVersion = await VersionOfAsync(),
        }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.employment.own_nobody_else"), (transfer.Status, Title(transfer)));
        Assert.Equal((0L, 0L), (await one.ScalarAsync<long>("select count(*) from hrm.employment_events where employment_id = $1 and kind <> 'hire'", Ct, mine), await one.ScalarAsync<long>("select count(*) from hrm.employments where company_id = $1", Ct, third.Company)));

        // With a second person the change waits for them.
        await one.UserAsync(Ct, null, "hr_admin");
        var asked = await one.PostAsync(me, $"{Employments}/{mine}/events", new { kind = "promotion", reasonCode = "merit", effectiveDate = Iso(o.Today), assignment = new { title = "Head of everything" }, rowVersion = await VersionOfAsync() }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
    }

    [Fact]
    public async Task X3_FR_XM_32_FR_HRM_ATT_39_field_duty_is_entered_and_ended_by_somebody_else_for_every_employment_of_one_s_own()
    {
        var r = await RigAsync();
        foreach (var employment in new[] { r.Mine, r.Other })
        {
            var body = new { employmentId = employment, validFrom = Iso(r.O.Today), area = new { latitude = 24.86m, longitude = 67.01m, radiusM = 300m } };
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Me, "/api/hrm/field-duty-assignments", body, Ct)).Status);
            var made = await _h.PostAsync(r.O.Approver, "/api/hrm/field-duty-assignments", body, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            var duty = made.Json.GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(r.Me, $"/api/hrm/field-duty-assignments/{duty}/cancel", new { reason = "mine" }, Ct)).Status);
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.O.Approver, $"/api/hrm/field-duty-assignments/{duty}/cancel", new { reason = "test" }, Ct)).Status);
        }

        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(r.Me, "/api/hrm/field-duty-assignments", new { employmentId = r.Colleague, validFrom = Iso(r.O.Today), area = new { latitude = 24.86m, longitude = 67.01m, radiusM = 300m } }, Ct)).Status);
    }

    [Fact]
    public async Task X3_FR_HRM_ONB_03_FR_XM_32_an_exit_HR_recorded_on_a_second_employment_is_no_more_known_to_the_person_than_one_on_the_first()
    {
        var r = await RigAsync();
        foreach (var employment in new[] { r.Mine, r.Other })
        {
            // Nobody records an exit of their own but the resignation they send.
            var own = await _h.PostAsync(r.Me, Separations, new { employmentId = employment, kind = "retirement", lastWorkingDay = Iso(r.O.Today.AddDays(10)) }, Ct);
            Assert.True(own.Status is HttpStatusCode.Forbidden or HttpStatusCode.Conflict, own.Body);

            var made = await _h.PostAsync(r.O.Hr, Separations, new { employmentId = employment, kind = "termination", lastWorkingDay = Iso(r.O.Today.AddDays(10)), exitReasonCode = "relocation", note = "TEST-HR-WORDS" }, Ct);
            Assert.True(made.Status == HttpStatusCode.Accepted, made.Body);
            var id = made.Json.GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Me, $"{Separations}/{id}", Ct)).Status);
            Assert.DoesNotContain(id.ToString(), (await _h.GetAsync(r.Me, $"{Separations}?companyId={(employment == r.Mine ? r.O.Company : r.Second.Company)}", Ct)).Body, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Me, $"/api/aud/history/hrm.separations/{id}", Ct)).Status);
            Assert.NotEqual(HttpStatusCode.OK, (await _h.PutAsync(r.Me, $"{Separations}/{id}/exit-data", new { exitReasonCode = "death" }, Ct)).Status);

            // Another HR administrator reads all of it.
            var hr = await _h.GetAsync(r.O.Approver, $"{Separations}/{id}", Ct);
            Assert.Contains("TEST-HR-WORDS", hr.Body, StringComparison.Ordinal);

            // Accepted: the person knows of it, without HR's words, on either employment.
            Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.O.Approver, $"/api/wf/tasks/{await TaskAsync(id)}/approve", new { comment = "agreed" }, Ct)).Status);
            var known = await _h.GetAsync(r.Me, $"{Separations}/{id}", Ct);
            Assert.True(known.Status == HttpStatusCode.OK, known.Body);
            Assert.DoesNotContain("TEST-HR-WORDS", known.Body, StringComparison.Ordinal);
            Assert.True(known.Json.GetProperty("separation").GetProperty("mine").GetBoolean());
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(r.Me, $"/api/aud/history/hrm.separations/{id}", Ct)).Status);
        }
    }

    [Fact]
    public async Task X3_FR_HRM_ONB_13_the_note_and_the_reason_of_a_resignation_are_read_by_HR_and_the_sender_and_not_by_the_line_manager_or_payroll()
    {
        var r = await RigAsync();
        var (managerEmployment, manager) = await r.O.HireAsync("line_manager");
        var (_, sender) = await r.O.HireAsync("employee", managerEmployment);
        var payroll = await _h.UserAsync(Ct, null, "payroll_manager");
        var auditor = await _h.UserAsync(Ct, null, "auditor");
        var sent = await _h.PostAsync(sender, Separations, new { requestedLastDay = Iso(r.O.Today.AddDays(20)), exitReasonCode = "relocation", note = "TEST-ONLY-FOR-HR" }, Ct);
        Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
        var id = sent.Json.GetProperty("id").GetGuid();

        var mine = (await _h.GetAsync(sender, $"{Separations}/{id}", Ct)).Json.GetProperty("separation");
        Assert.Equal(("relocation", "TEST-ONLY-FOR-HR"), (mine.GetProperty("exitReasonCode").GetString(), mine.GetProperty("reasonNote").GetString()));
        var hr = (await _h.GetAsync(r.O.Approver, $"{Separations}/{id}", Ct)).Json.GetProperty("separation");
        Assert.Equal(("relocation", "TEST-ONLY-FOR-HR"), (hr.GetProperty("exitReasonCode").GetString(), hr.GetProperty("reasonNote").GetString()));

        // What HR writes with a change of the person's employment is HR's in the same way.
        var member = await _h.ScalarAsync<Guid>("select employment_id from hrm.separations where id = $1", Ct, id);
        var change = await _h.PostAsync(r.O.Approver, $"{Employments}/{member}/events", new { kind = "promotion", reasonCode = "merit", effectiveDate = Iso(r.O.Today), assignment = new { title = "Senior officer" }, notes = "TEST-ONLY-FOR-HR", rowVersion = await VersionAsync(member) }, Ct);
        Assert.True(change.Status == HttpStatusCode.Created, change.Body);
        var evt = await _h.ScalarAsync<Guid>("select id from hrm.employment_events where employment_id = $1 and kind = 'promotion'", Ct, member);
        Assert.Contains("TEST-ONLY-FOR-HR", (await _h.GetAsync(r.O.Approver, $"{Employments}/{member}/timeline", Ct)).Body, StringComparison.Ordinal);

        // Somebody of payroll whom the customer lets read the changes sees the change and not HR's words; the shipped manager reads no changes at all.
        await _h.AssignAsync(payroll, await _h.RoleAsync(Ct, ["hrm.employment_events.read", "hrm.employments.read"], [("*", "all")], [("*", "class:personal", "masked"), ("*", "class:restricted", "hidden")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Contains("promotion", (await _h.GetAsync(payroll, $"{Employments}/{member}/timeline", Ct)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(manager, $"{Employments}/{member}/timeline", Ct)).Status);

        // The manager decides on the dates; the words stand nowhere they look: the page, the list, the approval, the history.
        var page = await _h.GetAsync(manager, $"{Separations}/{id}", Ct);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Equal(Iso(r.O.Today.AddDays(20)), page.Json.GetProperty("separation").GetProperty("requestedLastDay").GetString());
        var instance = await _h.ScalarAsync<Guid>("select workflow_instance_id from hrm.separations where id = $1", Ct, id);
        foreach (var reader in new[] { manager, payroll, auditor })
        {
            foreach (var path in new[] { $"{Separations}/{id}", $"{Separations}?companyId={r.O.Company}", $"/api/wf/tasks/{await TaskAsync(id)}", $"/api/wf/instances/{instance}", $"/api/aud/history/hrm.separations/{id}",
                $"{Employments}/{member}/timeline", $"/api/hrm/employment-events/{evt}", $"/api/hrm/employment-events?employmentId={member}", $"/api/aud/history/hrm.employment_events/{evt}" })
            {
                var read = await _h.GetAsync(reader, path, Ct);
                Assert.True(!read.Body.Contains("TEST-ONLY-FOR-HR", StringComparison.Ordinal) && !read.Body.Contains("relocation", StringComparison.Ordinal), path + ": " + read.Body);
            }
        }
    }
}
