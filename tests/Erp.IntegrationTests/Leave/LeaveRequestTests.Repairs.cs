#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Globalization;
using System.Net;
using System.Text.Json;
using Erp.Hrm.Contracts.Compensation;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Leave;

/// <summary>CR-230 (R-3230 to R-3249): the differences the test chapter "Leave and holidays" found, each with the case that shows it. <b>Every number here is fictional</b> (AS-4).</summary>
public sealed partial class LeaveRequestTests
{
    private static async Task FinishAsync(JobRig rig) => await rig.RunUntilIdleAsync(rig.Worker(), Ct);

    /// <summary>D1 (R-3231): the shipped role HR Admin starts the preview, the grants and the expiry of a company by itself and follows them; nobody else's company, and nothing of the job centre.</summary>
    [Fact]
    public async Task FR_HRM_LVE_11_CR_230_HR_prepares_the_year_end_and_posts_what_is_due_with_the_shipped_role()
    {
        var o = await OrgAsync();
        var e = await HireAsync(o, new DateOnly(Prev - 1, 1, 1));
        var type = await TypeAsync(o, "ANNUAL");
        var yearly = await TypeAsync(o, "YEARLY");
        await PolicyAsync(o, Rule("ANNUAL", new { carryForward = new { cap = 5 } }), new { leaveType = "YEARLY", entitlement = new { model = "fixed_yearly", quantity = 6, proRata = "none" } });
        await GrantAsync(o, e, type, 10m, new DateOnly(Prev, 1, 1));
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);

        const string prepare = "/api/hrm/leave-year-end-runs/prepare";
        var asked = await _h.PostAsync(o.Admin, prepare, new { companyId = o.Company, leaveYear = Prev }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var run = asked.Json.GetProperty("jobRunId").GetGuid();
        Assert.Equal("queued", (await _h.GetAsync(o.Admin, $"/api/hrm/leave-year-end-runs/preparations/{run}", Ct)).Json.GetProperty("status").GetString());
        await FinishAsync(rig);
        Assert.Equal("succeeded", (await _h.GetAsync(o.Admin, $"/api/hrm/leave-year-end-runs/preparations/{run}", Ct)).Json.GetProperty("status").GetString());
        Assert.Equal((long)Prev, await _h.ScalarAsync<long>("select leave_year::bigint from hrm.leave_year_end_runs where company_id = $1 and status = 'preview'", Ct, o.Company));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(o.Admin, $"/api/hrm/leave-postings/{run}", Ct)).Status); // each kind of work under its own right

        // What is due, posted once however often it is started.
        for (var i = 0; i < 2; i++)
        {
            var due = await _h.PostAsync(o.Admin, "/api/hrm/leave-postings", new { companyId = o.Company, kind = "grants" }, Ct);
            Assert.True(due.Status == HttpStatusCode.Accepted, due.Body);
            await FinishAsync(rig);
            Assert.Equal("succeeded", (await _h.GetAsync(o.Admin, $"/api/hrm/leave-postings/{due.Json.GetProperty("jobRunId").GetGuid()}", Ct)).Json.GetProperty("status").GetString());
        }

        Assert.Equal(6m, await SumAsync(e, yearly, Today.Year));
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(o.Admin, "/api/hrm/leave-postings", new { companyId = o.Company, kind = "expiry" }, Ct)).Status);
        await FinishAsync(rig);

        Assert.Contains("errors.hrm.leave.run.kind", (await _h.PostAsync(o.Admin, "/api/hrm/leave-postings", new { companyId = o.Company, kind = "all" }, Ct)).Body, StringComparison.Ordinal);
        Assert.Contains("errors.hrm.leave.year_end.year_required", (await _h.PostAsync(o.Admin, prepare, new { companyId = o.Company, leaveYear = 26 }, Ct)).Body, StringComparison.Ordinal);

        // The right counts for the company it was given for; an employee has none; the job centre itself stays closed to HR.
        var elsewhere = await _h.UserAsync(Ct);
        await _h.AssignAsync(elsewhere, await _h.RoleIdAsync("hr_admin", Ct), await _h.CompanyAsync(Ct), Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(elsewhere, prepare, new { companyId = o.Company, leaveYear = Prev }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(elsewhere, $"/api/hrm/leave-year-end-runs/preparations/{run}", Ct)).Status);
        var employee = await _h.UserAsync(Ct, null, "employee");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(employee, prepare, new { companyId = o.Company, leaveYear = Prev }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(o.Admin, "/api/jobs/definitions", Ct)).Status);

        // Why a run failed is told as a text only, never as whatever the run noted (R-3436).
        foreach (var (noted, told) in new[] { ("errors.job.requester_lost_permission: hrm.leave_ledger.post", "errors.job.requester_lost_permission"), ("Npgsql: relation of host db-1 does not exist", null) })
        {
            await _h.ExecAsync("update job.runs set status = 'failed', error = $2 where id = $1", Ct, run, noted);
            Assert.Equal(told, (await _h.GetAsync(o.Admin, $"/api/hrm/leave-year-end-runs/preparations/{run}", Ct)).Json.GetProperty("error").GetString());
        }

        // A year that is closed is said at once.
        await _h.ExecAsync("update hrm.leave_year_end_runs set status = 'applied' where company_id = $1 and status = 'preview'", Ct, o.Company);
        Assert.Contains("errors.hrm.leave.year_end.already_applied", (await _h.PostAsync(o.Admin, prepare, new { companyId = o.Company, leaveYear = Prev }, Ct)).Body, StringComparison.Ordinal);
    }

    /// <summary>R-3230: an entry of the ledger is made and reversed by somebody else, whichever of the person's employments it stands in; the page is told.</summary>
    [Fact]
    public async Task FR_HRM_LVE_10_CR_230_R_3230_an_entry_of_ones_own_leave_is_made_and_reversed_by_somebody_else()
    {
        var o = await OrgAsync();
        var type = await TypeAsync(o, "ANNUAL");
        await PolicyAsync(o, Rule("ANNUAL"));
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var mine = await HireAsync(o, Base.AddYears(-2), o.Admin, person: person);
        var body = new { leaveTypeId = type, kind = "grant", quantity = 5m, entryDate = Iso(new DateOnly(Base.Year, 1, 1)), reason = "Test" };

        var refused = await _h.PostAsync(o.Admin, $"{Employments}/{mine}/leave-ledger", body, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.leave.own_ledger"), (refused.Status, refused.Json.GetProperty("title").GetString()));
        var made = await _h.PostAsync(o.SecondHr, $"{Employments}/{mine}/leave-ledger", body, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var entry = made.Json.GetProperty("id").GetGuid();
        var undone = await _h.PostAsync(o.Admin, $"/api/hrm/leave-ledger/{entry}/reverse", new { reason = "Mine" }, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.leave.own_ledger"), (undone.Status, undone.Json.GetProperty("title").GetString()));
        Assert.Equal(5m, await SumAsync(mine, type));
        Assert.True((await _h.GetAsync(o.Admin, $"{Employments}/{mine}/leave-balances", Ct)).Json.GetProperty("own").GetBoolean());
        Assert.False((await _h.GetAsync(o.SecondHr, $"{Employments}/{mine}/leave-balances", Ct)).Json.GetProperty("own").GetBoolean());

        // An employment without a sign-in of its own is the person's all the same.
        await _h.ExecAsync("update hrm.employments set user_ref = null where id = $1", Ct, mine);
        var there = await _h.CompanyAsync(Ct);
        var second = o with { Company = there, Place = await _h.PlaceAsync(there, Ct) };
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $2 where id = $1", Ct, mine, new DateOnly(Base.Year, 1, 2));
        await HireAsync(second, new DateOnly(Base.Year, 1, 3), o.Admin, person: person);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(o.Admin, $"{Employments}/{mine}/leave-ledger", body, Ct)).Status);
        Assert.Equal(HttpStatusCode.Created, (await _h.PostAsync(o.SecondHr, $"/api/hrm/leave-ledger/{entry}/reverse", new { reason = "Entered twice" }, Ct)).Status);
    }

    /// <summary>D2 and D3 (R-3232): the preview of a change is that of the change, not of a second leave beside the old one, and the balance after it is right also when the leave moves to an earlier day.</summary>
    [Fact]
    public async Task FR_HRM_LVE_06_CR_230_the_preview_of_a_longer_shorter_or_earlier_leave_is_allowed_and_adds_up()
    {
        var o = await OrgAsync();
        var s = await StaffAsync(o);
        var type = await TypeAsync(o, "ANNUAL");
        await PolicyAsync(o, Rule("ANNUAL"));
        await GrantAsync(o, s.Employment, type, 10m);
        var monday = Base.AddDays(7);
        var a = (await _h.PostAsync(s.User, Requests, Ask(type, monday, monday.AddDays(1)), Ct)).Json.GetProperty("id").GetGuid();
        await ApproveAsync(s.ManagerUser, a);

        async Task<JsonElement> PreviewAsync(DateOnly from, DateOnly to, object? about = null)
        {
            var body = JsonSerializer.SerializeToNode(new { leaveTypeId = type, startDate = Iso(from), endDate = Iso(to) })!.AsObject();
            foreach (var p in about is null ? [] : JsonSerializer.SerializeToElement(about).EnumerateObject())
            {
                body[p.Name] = p.Value.GetGuid();
            }

            var answer = await _h.PostAsync(s.User, $"{Requests}/preview", body, Ct);
            Assert.True(answer.Status == HttpStatusCode.OK, answer.Body);
            return answer.Json;
        }

        static (bool, decimal, decimal) Sum(JsonElement p) => (p.GetProperty("allowed").GetBoolean(), p.GetProperty("plan").GetProperty("total").GetDecimal(), p.GetProperty("plan").GetProperty("after").GetDecimal());
        Assert.Equal("errors.hrm.leave.request.overlap", (await PreviewAsync(monday, monday.AddDays(2))).GetProperty("error").GetString()); // a second leave beside it
        Assert.Equal((true, 3m, 7m), Sum(await PreviewAsync(monday, monday.AddDays(2), new { modifiesRequestId = a }))); // longer
        Assert.Equal((true, 1m, 9m), Sum(await PreviewAsync(monday, monday, new { modifiesRequestId = a }))); // shorter
        Assert.Equal((true, 4m, 6m), Sum(await PreviewAsync(monday.AddDays(-7), monday.AddDays(-4), new { modifiesRequestId = a }))); // a week earlier

        // The change the preview allowed is accepted, and its approver sees the same balance.
        var change = await _h.PostAsync(s.User, $"{Requests}/{a}/change", Ask(type, monday.AddDays(-7), monday.AddDays(-4)), Ct);
        Assert.True(change.Status == HttpStatusCode.Accepted, change.Body);
        var b = change.Json.GetProperty("id").GetGuid();
        Assert.Equal(6m, (await _h.GetAsync(s.ManagerUser, $"{Requests}/{b}/details", Ct)).Json.GetProperty("impact").GetProperty("after").GetDecimal());

        // Sent back, it is a draft again: its own preview knows it, and the phone offers to withdraw it, not to cancel it.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.ManagerUser, $"/api/wf/tasks/{await PendingTaskAsync(b)}/return", new { comment = "One day less, please" }, Ct)).Status);
        Assert.Equal((true, 3m, 7m), Sum(await PreviewAsync(monday.AddDays(-7), monday.AddDays(-5), new { requestId = b })));
        var row = (await _h.GetAsync(s.User, "/api/hrm/me/leave/requests", Ct)).Json.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == b);
        Assert.Equal("submit,edit,withdraw", string.Join(',', row.GetProperty("actions").EnumerateArray().Select(x => x.GetString())));

        // A leave that is not one's own to change does not exist for the preview.
        var other = await StaffAsync(o);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(other.User, $"{Requests}/preview", new { leaveTypeId = type, startDate = Iso(monday), modifiesRequestId = a }, Ct)).Status);
        Assert.Contains("errors.hrm.leave.request.not_approved", (await _h.PostAsync(s.User, $"{Requests}/preview", new { leaveTypeId = type, startDate = Iso(monday), modifiesRequestId = b }, Ct)).Body, StringComparison.Ordinal);
    }

    /// <summary>D7 (R-3236): leave counted in hours is named in hours, in the title of its approval and in the report of waiting requests; leave in days as before.</summary>
    [Fact]
    public async Task FR_HRM_LVE_04_CR_230_leave_in_hours_is_named_in_hours_in_the_approval_and_the_report()
    {
        var o = await OrgAsync();
        var s = await StaffAsync(o);
        var shortLeave = await TypeAsync(o, "SHORT", new { counting = "hours", unit = "hour" });
        var annual = await TypeAsync(o, "ANNUAL");
        await PolicyAsync(o, Rule("SHORT"), Rule("ANNUAL"));
        await GrantAsync(o, s.Employment, shortLeave, 16m);
        await GrantAsync(o, s.Employment, annual, 5m);
        var tenant = await _h.UserAsync(Ct, null, "tenant_admin");
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(tenant, "/api/cfg/settings/hrm.leave.hours_per_day", new { layer = "company", scopeId = o.Company, value = 8, reason = "test" }, Ct)).Status);
        var hours = await _h.PostAsync(s.User, Requests, Ask(shortLeave, Base, hours: 2m), Ct);
        Assert.True(hours.Status == HttpStatusCode.Accepted, hours.Body);
        var days = await _h.PostAsync(s.User, Requests, Ask(annual, Base.AddDays(1), startPart: "first_half"), Ct);
        Assert.True(days.Status == HttpStatusCode.Accepted, days.Body);

        var titles = (await _h.GetAsync(s.User, "/api/wf/my-requests", Ct)).Json.EnumerateArray().ToDictionary(x => x.GetProperty("documentId").GetGuid(), x => x.GetProperty("title"));
        var inHours = titles[hours.Json.GetProperty("id").GetGuid()];
        Assert.EndsWith($": {Iso(Base)}, 2 hours", inHours.GetProperty("en").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("2 گھنٹے", inHours.GetProperty("ur").GetString(), StringComparison.Ordinal);
        Assert.EndsWith("0.5 days", titles[days.Json.GetProperty("id").GetGuid()].GetProperty("en").GetString(), StringComparison.Ordinal);

        var report = await _h.GetAsync(o.Admin, $"/api/hrm/leave/reports/pending_requests?companyId={o.Company}", Ct);
        Assert.Equal("ANNUAL:0.5,SHORT:2", string.Join(',', report.Json.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("leaveTypeCode").GetString() + ":" + (x.GetProperty("days").GetDecimal() / 1.0000m).ToString("0.##", CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal)));
    }

    /// <summary>D5 and D19 (R-3235): the balance of today names the approved leave still to come; a person is not shown a type whose rule is for somebody else, HR sees them all.</summary>
    [Fact]
    public async Task FR_HRM_LVE_10_FR_HRM_LVE_03_CR_230_a_balance_names_leave_to_come_and_a_person_sees_only_their_own_types()
    {
        var o = await OrgAsync();
        var s = await StaffAsync(o, gender: "male");
        var annual = await TypeAsync(o, "ANNUAL");
        await TypeAsync(o, "MATERN");
        await TypeAsync(o, "UNLISTED");
        var had = await TypeAsync(o, "HAD");
        await PolicyAsync(o, Rule("ANNUAL"), Rule("MATERN", new { eligibility = new { genders = new[] { "female" } } }));
        await GrantAsync(o, s.Employment, annual, 10m, new DateOnly(Today.Year, 1, 1));
        await _h.PostAsync(o.Admin, $"{Employments}/{s.Employment}/leave-ledger", new { leaveTypeId = had, kind = "opening", quantity = 1, entryDate = Iso(new DateOnly(Today.Year, 1, 1)), reason = "Before the policy" }, Ct);
        if (Base.Year != Today.Year)
        {
            await GrantAsync(o, s.Employment, annual, 10m); // the planned week lies in the next leave year
        }

        var a = (await _h.PostAsync(s.User, Requests, Ask(annual, Base, Base.AddDays(1)), Ct)).Json.GetProperty("id").GetGuid();
        await ApproveAsync(s.ManagerUser, a);

        static string Codes(JsonElement of) => string.Join(',', of.GetProperty("balances").EnumerateArray().Select(b => b.GetProperty("code").GetString()));
        var asOf = Base.Year == Today.Year ? Today : new DateOnly(Base.Year, 1, 1);
        var own = (await _h.GetAsync(s.User, $"/api/hrm/my/leave-balances?asOf={Iso(asOf)}", Ct)).Json;
        Assert.Equal("ANNUAL,HAD,UNLISTED", Codes(own)); // MATERN is for somebody else; UNLISTED is covered by no rule and says so (contract of the app)
        var line = own.GetProperty("balances")[0];
        Assert.Equal((10m, 2m, 8m), (line.GetProperty("balance").GetDecimal(), line.GetProperty("approvedAhead").GetDecimal(), line.GetProperty("afterApproved").GetDecimal()));
        var onTheDay = (await _h.GetAsync(s.User, $"/api/hrm/my/leave-balances?asOf={Iso(Base)}", Ct)).Json.GetProperty("balances")[0];
        Assert.Equal((8m, 0m, 8m), (onTheDay.GetProperty("balance").GetDecimal(), onTheDay.GetProperty("approvedAhead").GetDecimal(), onTheDay.GetProperty("afterApproved").GetDecimal()));
        Assert.Equal("ANNUAL,HAD,UNLISTED", Codes((await _h.GetAsync(s.User, "/api/hrm/me/leave/summary", Ct)).Json));
        Assert.Equal("ANNUAL,HAD,MATERN,UNLISTED", Codes((await _h.GetAsync(o.Admin, $"{Employments}/{s.Employment}/leave-balances", Ct)).Json));

        // Without any policy nothing is hidden: the person sees that nothing is set up yet.
        var bare = await OrgAsync();
        var user = await _h.UserAsync(Ct, null, "employee");
        await HireAsync(bare, Base.AddYears(-1), user);
        await TypeAsync(bare, "ANNUAL");
        Assert.Equal("ANNUAL", Codes((await _h.GetAsync(user, "/api/hrm/my/leave-balances", Ct)).Json));
    }

    /// <summary>
    /// D10 (R-3233, R-3234): TEST ONLY 5 days that expire and a yearly grant of 12. A leaver's correction takes back of the grant, so the days that expire go along with their last day; and when the move is
    /// recorded after they have lapsed, the lapse is taken back, so the old company ends at zero and not below.
    /// </summary>
    [Theory]
    [InlineData("carry")]
    [InlineData("encash")]
    public async Task FR_XM_30_FR_HRM_LVE_02_CR_230_days_that_expire_keep_their_last_day_on_a_move_and_a_late_move_leaves_nothing_below_zero(string choice)
    {
        var first = await OrgAsync();
        var second = first with { Company = await _h.CompanyAsync(Ct) };
        second = second with { Place = await _h.PlaceAsync(second.Company, Ct) };
        await NoTransferApprovalAsync(first.Company);
        await NoTransferApprovalAsync(second.Company);
        var year = Prev; // a whole year behind us: the lapse has been posted long before the move is recorded
        var march = new DateOnly(year, 3, 1);
        var annual = await TypeAsync(first, "ANNUAL");
        var there = await TypeAsync(second, "ANNUAL");
        await PolicyAsync(first, new { leaveType = "ANNUAL", entitlement = new { model = "fixed_yearly", quantity = 12, proRata = "months_started" } });
        var e = await HireAsync(first, new DateOnly(year, 1, 1));
        var lot = await _h.PostAsync(first.Admin, $"{Employments}/{e}/leave-ledger", new { leaveTypeId = annual, kind = "grant", quantity = 5, entryDate = Iso(new DateOnly(year, 1, 2)), expiresOn = Iso(new DateOnly(year, 3, 31)), reason = "TEST ONLY" }, Ct);
        Assert.True(lot.Status == HttpStatusCode.Created, lot.Body);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunJobAsync(rig, "hrm.leave_accrual", new { employment_id = e }, first.Company);
        await RunJobAsync(rig, "hrm.leave_expiry", new { }, first.Company);
        Assert.Equal(-5m, await _h.ScalarAsync<decimal>("select quantity from hrm.leave_ledger where employment_id = $1 and kind = 'lapse'", Ct, e));

        var next = await TransferAsync(first, second, e, march, choice);
        await DispatchAsync(rig);

        // Two months of twelve are due (2 days), and the 5 that expire on 31 March were still there on 28 February.
        Assert.Equal(0m, await SumAsync(e, annual, year));
        Assert.Equal("-5,5", await _h.ScalarAsync<string>("select string_agg(trim_scale(quantity)::text, ',' order by quantity) from hrm.leave_ledger where employment_id = $1 and kind = 'lapse'", Ct, e));
        if (choice == "carry")
        {
            Assert.Equal($"2:none,5:{year}-03-31", await _h.ScalarAsync<string>("select string_agg(trim_scale(quantity)::text || ':' || coalesce(expires_on::text, 'none'), ',' order by quantity) from hrm.leave_ledger where employment_id = $1 and kind = 'transfer_in'", Ct, next));
        }
        else
        {
            Assert.Equal(-7m, await _h.ScalarAsync<decimal>("select quantity from hrm.leave_ledger where employment_id = $1 and kind = 'encashment'", Ct, e));
            Assert.Equal(string.Empty, await KindsAsync(next, there));
        }

        // The nightly job finds nothing left to lapse in the old company.
        await RunJobAsync(rig, "hrm.leave_expiry", new { }, first.Company);
        Assert.Equal(0m, await SumAsync(e, annual, year));
    }

    /// <summary>R-3240 (product owner, 2026-12-28): leave that has begun is given back only with somebody's approval, also when the policy asks none and also when HR cancels it; leave still to come as before.</summary>
    [Fact]
    public async Task FR_HRM_LVE_06_FR_XM_32_CR_230_leave_that_has_begun_is_cancelled_only_with_an_approval()
    {
        var o = await OrgAsync();
        var s = await StaffAsync(o);
        var annual = await TypeAsync(o, "ANNUAL");
        var casual = await TypeAsync(o, "CASUAL");
        await PolicyAsync(o, Rule("ANNUAL"), Rule("CASUAL"));
        await GrantAsync(o, s.Employment, annual, 5m, new DateOnly(Today.Year, 1, 1));
        await GrantAsync(o, s.Employment, casual, 5m);

        async Task<Guid> ApprovedAsync(Guid type, DateOnly day)
        {
            var sent = await _h.PostAsync(s.User, Requests, Ask(type, day), Ct);
            Assert.True(sent.Status == HttpStatusCode.Accepted, sent.Body);
            var id = sent.Json.GetProperty("id").GetGuid();
            await ApproveAsync(s.ManagerUser, id);
            return id;
        }

        foreach (var by in new[] { s.User, o.Admin })
        {
            var begun = await ApprovedAsync(annual, Today);
            var asked = await _h.PostAsync(by, $"{Requests}/{begun}/cancel", new { reason = "I worked" }, Ct);
            Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
            Assert.Equal("cancel_requested", await StatusAsync(begun));
            Assert.Equal(4m, await SumAsync(s.Employment, annual, Today.Year)); // nothing comes back before the decision
            await ApproveAsync(s.ManagerUser, begun, "hrm.leave_cancellation");
            Assert.Equal("cancelled", await StatusAsync(begun));
            Assert.Equal(5m, await SumAsync(s.Employment, annual, Today.Year));
        }

        var ahead = await ApprovedAsync(casual, Base);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.User, $"{Requests}/{ahead}/cancel", new { reason = "Plans changed" }, Ct)).Status);
        Assert.Equal(5m, await SumAsync(s.Employment, casual));
    }

    /// <summary>
    /// R-3430: TEST ONLY 10 days; three approved days are moved two weeks earlier to two days. Between the new and the old days nothing is there twice: not on the page, not in the preview of another leave,
    /// not in what a move to another company takes along. <paramref name="older"/>: an entry an earlier version wrote on the first day of the new leave counts the same.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FR_HRM_LVE_06_FR_XM_30_CR_230_R_3430_leave_moved_to_an_earlier_day_gives_its_days_back_only_once(bool older)
    {
        var first = await OrgAsync();
        var second = first with { Company = await _h.CompanyAsync(Ct) };
        second = second with { Place = await _h.PlaceAsync(second.Company, Ct) };
        await NoTransferApprovalAsync(first.Company);
        await NoTransferApprovalAsync(second.Company);
        var s = await StaffAsync(first);
        var annual = await TypeAsync(first, "ANNUAL");
        var there = await TypeAsync(second, "ANNUAL");
        await PolicyAsync(first, Rule("ANNUAL"));
        var monday = new DateOnly(Prev, 3, 1); // behind us, so the move is in force
        while (monday.DayOfWeek != DayOfWeek.Monday)
        {
            monday = monday.AddDays(1);
        }

        await GrantAsync(first, s.Employment, annual, 10m, new DateOnly(Prev, 2, 1));
        var a = (await _h.PostAsync(s.User, Requests, Ask(annual, monday.AddDays(14), monday.AddDays(16)), Ct)).Json.GetProperty("id").GetGuid();
        await ApproveAsync(s.ManagerUser, a);
        var change = await _h.PostAsync(s.User, $"{Requests}/{a}/change", Ask(annual, monday, monday.AddDays(1)), Ct);
        Assert.True(change.Status == HttpStatusCode.Accepted, change.Body);
        await ApproveAsync(s.ManagerUser, change.Json.GetProperty("id").GetGuid());
        if (older)
        {
            await _h.ExecAsync("alter table hrm.leave_ledger disable trigger user", Ct);
            await _h.ExecAsync("update hrm.leave_ledger set entry_date = $2 where employment_id = $1 and kind = 'usage_reversal'", Ct, s.Employment, monday);
            await _h.ExecAsync("alter table hrm.leave_ledger enable trigger user", Ct);
        }
        else
        {
            Assert.Equal(monday.AddDays(14), await _h.ScalarAsync<DateOnly>("select entry_date from hrm.leave_ledger where employment_id = $1 and kind = 'usage_reversal'", Ct, s.Employment));
        }

        var line = (await _h.GetAsync(s.User, $"/api/hrm/my/leave-balances?asOf={Iso(monday.AddDays(7))}", Ct)).Json.GetProperty("balances")[0];
        Assert.Equal((8m, 0m, 8m), (line.GetProperty("balance").GetDecimal(), line.GetProperty("approvedAhead").GetDecimal(), line.GetProperty("afterApproved").GetDecimal()));
        var plan = (await _h.PostAsync(s.User, $"{Requests}/preview", Ask(annual, monday.AddDays(7)), Ct)).Json.GetProperty("plan");
        Assert.Equal((8m, 7m), (plan.GetProperty("balance").GetDecimal(), plan.GetProperty("after").GetDecimal()));

        // The amount set aside, and what a leaver of that day would be paid for, count the same days.
        async Task<string> OwedAsync() => (await InCustomerScopeAsync(sp => sp.GetServices<ILiabilityCalculator>().Single(c => c.Kind == "leave_encashment").CalculateAsync(s.Employment, monday.AddDays(7), Ct))).Basis ?? string.Empty;
        Assert.Contains($"ANNUAL {Prev}: balance 8 ", await OwedAsync(), StringComparison.Ordinal);
        await _h.ExecAsync("update hrm.employments set separation_date = $2 where id = $1", Ct, s.Employment, monday.AddDays(7));
        Assert.Contains($"ANNUAL {Prev}: balance 8 ", await OwedAsync(), StringComparison.Ordinal);
        await _h.ExecAsync("update hrm.employments set separation_date = null where id = $1", Ct, s.Employment);

        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        var next = await TransferAsync(first, second, s.Employment, monday.AddDays(8), "carry");
        await DispatchAsync(rig);
        Assert.Equal((8m, 0m), (await SumAsync(next, there, Prev), await SumAsync(s.Employment, annual, Prev)));
    }

    /// <summary>R-3431, R-3437, R-3438: a change says before it is sent that it can never be approved (a day of the old leave is in a locked period, a change is open), needs notice only for new days, and names what comes back.</summary>
    [Fact]
    public async Task FR_HRM_LVE_06_FR_XM_26_CR_230_a_change_that_cannot_be_approved_is_not_sent_and_fewer_days_need_no_notice()
    {
        var o = await OrgAsync();
        var s = await StaffAsync(o);
        var type = await TypeAsync(o, "ANNUAL");
        var casual = await TypeAsync(o, "CASUAL");
        await PolicyAsync(o, Rule("ANNUAL", new { minNoticeDays = 90 }), Rule("CASUAL", new { minNoticeDays = 90 })); // TEST ONLY: more than the days until the leave; HR is not held to it
        await GrantAsync(o, s.Employment, type, 10m);
        await GrantAsync(o, s.Employment, casual, 10m);
        var a = (await _h.PostAsync(o.Admin, Requests, Ask(type, Base, Base.AddDays(3), employment: s.Employment), Ct)).Json.GetProperty("id").GetGuid();
        await ApproveAsync(s.ManagerUser, a);
        async Task<JsonElement> PreviewAsync(DateOnly from, DateOnly to, Guid? other = null) =>
            (await _h.PostAsync(s.User, $"{Requests}/preview", new { leaveTypeId = other ?? type, startDate = Iso(from), endDate = Iso(to), modifiesRequestId = a }, Ct)).Json;

        // Coming back earlier needs no notice, a day more does.
        var fewer = await PreviewAsync(Base, Base.AddDays(1));
        Assert.True(fewer.GetProperty("allowed").GetBoolean(), fewer.GetRawText());
        Assert.Equal((4m, 2m), (fewer.GetProperty("plan").GetProperty("returned").GetDecimal(), fewer.GetProperty("plan").GetProperty("total").GetDecimal()));
        Assert.Equal(8m, fewer.GetProperty("plan").GetProperty("after").GetDecimal());
        Assert.True((await PreviewAsync(Base.AddDays(2), Base.AddDays(3))).GetProperty("allowed").GetBoolean()); // shorter at the start
        foreach (var asked in new[] { await PreviewAsync(Base, Base.AddDays(4)), await PreviewAsync(Base.AddDays(7), Base.AddDays(8)), await PreviewAsync(Base, Base.AddDays(1), casual) })
        {
            Assert.Equal("errors.hrm.leave.request.notice", asked.GetProperty("error").GetString()); // longer, on other days, of another type
        }

        // Saving and sending judge the same (R-3437, product owner): shorter goes to the manager and is approved, longer is refused.
        var c = (await _h.PostAsync(o.Admin, Requests, Ask(type, Base.AddDays(14), Base.AddDays(16), employment: s.Employment), Ct)).Json.GetProperty("id").GetGuid();
        await ApproveAsync(s.ManagerUser, c);
        var longer = await _h.PostAsync(s.User, $"{Requests}/{c}/change", Ask(type, Base.AddDays(14), Base.AddDays(17)), Ct);
        Assert.Contains("errors.hrm.leave.request.notice", longer.Body, StringComparison.Ordinal);
        var saved = await _h.PostAsync(s.User, $"{Requests}/{c}/change", Ask(type, Base.AddDays(14), Base.AddDays(15), submit: false), Ct);
        Assert.True(saved.Status == HttpStatusCode.Created, saved.Body);
        var shorter = saved.Json.GetProperty("id").GetGuid();
        var submitted = await _h.PostAsync(s.User, $"{Requests}/{shorter}/submit", new { }, Ct);
        Assert.True(submitted.Status == HttpStatusCode.Accepted, submitted.Body);
        await ApproveAsync(s.ManagerUser, shorter);
        Assert.Equal(4m, await SumAsync(s.Employment, type)); // ten granted, four and two taken

        // One change at a time, said by the preview too.
        var draft = await _h.PostAsync(s.User, $"{Requests}/{a}/change", new { leaveTypeId = type, startDate = Iso(Base), endDate = Iso(Base.AddDays(1)), submit = false }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var second = await PreviewAsync(Base, Base);
        Assert.Equal((false, "errors.hrm.leave.request.change_open"), (second.GetProperty("allowed").GetBoolean(), second.GetProperty("error").GetString()));

        // Payroll locks the first two days: neither the draft nor another change of the days still open goes on.
        await LockAsync(o, s, Base.AddDays(-6), Base.AddDays(1));
        var b = draft.Json.GetProperty("id").GetGuid();
        foreach (var answer in new[]
                 {
                     await _h.PutAsync(s.User, $"{Requests}/{b}/draft", new { startDate = Iso(Base.AddDays(2)), endDate = Iso(Base.AddDays(3)) }, Ct),
                     await _h.PostAsync(s.User, $"{Requests}/{b}/submit", new { }, Ct),
                 })
        {
            Assert.True(answer.Status == HttpStatusCode.Conflict, answer.Body);
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(s.User, $"{Requests}/{b}/cancel", new { reason = "Not possible" }, Ct)).Status);
        var closed = await PreviewAsync(Base.AddDays(2), Base.AddDays(3));
        Assert.Equal((false, "errors.hrm.leave.request.change_locked", Iso(Base)), (closed.GetProperty("allowed").GetBoolean(), closed.GetProperty("error").GetString(), closed.GetProperty("details").GetProperty("date").GetString()));
        var sent = await _h.PostAsync(s.User, $"{Requests}/{a}/change", Ask(type, Base.AddDays(2), Base.AddDays(3)), Ct);
        Assert.True(sent.Status == HttpStatusCode.Conflict, sent.Body);
        Assert.Contains("errors.hrm.leave.request.change_locked", sent.Body, StringComparison.Ordinal);
        Assert.Equal("approved", await StatusAsync(a));
    }

    /// <summary>R-3435: while a second person is asked to confirm a year end, a new preview does not take its place.</summary>
    [Fact]
    public async Task FR_HRM_LVE_11_FR_XM_32_CR_230_a_new_preview_does_not_replace_the_one_that_waits_for_approval()
    {
        var o = await OrgAsync();
        var e = await HireAsync(o, new DateOnly(Prev - 1, 1, 1));
        var type = await TypeAsync(o, "ANNUAL");
        await PolicyAsync(o, Rule("ANNUAL"));
        await GrantAsync(o, e, type, 10m, new DateOnly(Prev, 1, 1));
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunJobAsync(rig, "hrm.leave_year_end", new { leave_year = Prev }, o.Company);
        var run = await _h.ScalarAsync<Guid>("select id from hrm.leave_year_end_runs where company_id = $1 and status = 'preview'", Ct, o.Company);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(o.Admin, $"/api/hrm/leave-year-end-runs/{run}/confirm", new { }, Ct)).Status);

        var again = await _h.PostAsync(o.SecondHr, "/api/hrm/leave-year-end-runs/prepare", new { companyId = o.Company, leaveYear = Prev }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.leave.year_end.pending"), (again.Status, again.Json.GetProperty("title").GetString()));
        await RunJobAsync(rig, "hrm.leave_year_end", new { leave_year = Prev }, o.Company, expectOk: false); // one queued before the confirmation was asked
        Assert.Equal("preview", await _h.ScalarAsync<string>("select status from hrm.leave_year_end_runs where id = $1", Ct, run));
    }

    /// <summary>R-3434: TEST ONLY 10 days on the last day and 4 that came ten days later and have lapsed since: the move takes the 10, and the lapse of the 4 stands.</summary>
    [Fact]
    public async Task FR_XM_30_CR_230_R_3434_a_late_move_leaves_the_lapse_of_leave_that_came_after_the_last_day()
    {
        var first = await OrgAsync();
        var second = first with { Company = await _h.CompanyAsync(Ct) };
        second = second with { Place = await _h.PlaceAsync(second.Company, Ct) };
        await NoTransferApprovalAsync(first.Company);
        await NoTransferApprovalAsync(second.Company);
        var annual = await TypeAsync(first, "ANNUAL");
        var there = await TypeAsync(second, "ANNUAL");
        await PolicyAsync(first, Rule("ANNUAL"));
        var e = await HireAsync(first, new DateOnly(Prev, 1, 1));
        await GrantAsync(first, e, annual, 10m, new DateOnly(Prev, 1, 1));
        var later = await _h.PostAsync(first.Admin, $"{Employments}/{e}/leave-ledger", new { leaveTypeId = annual, kind = "grant", quantity = 4, entryDate = Iso(new DateOnly(Prev, 3, 10)), expiresOn = Iso(new DateOnly(Prev, 3, 31)), reason = "TEST ONLY" }, Ct);
        Assert.True(later.Status == HttpStatusCode.Created, later.Body);
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await RunJobAsync(rig, "hrm.leave_expiry", new { }, first.Company);
        Assert.Equal(10m, await SumAsync(e, annual, Prev));

        var next = await TransferAsync(first, second, e, new DateOnly(Prev, 3, 1), "carry");
        await DispatchAsync(rig);
        Assert.Equal((10m, 0m), (await SumAsync(next, there, Prev), await SumAsync(e, annual, Prev)));
    }

    /// <summary>Payroll locks the attendance of the employee's pay group for the days given.</summary>
    private async Task LockAsync(Org o, Staff s, DateOnly start, DateOnly end)
    {
        var group = (Guid)(await _h.RowAsync("hrm.pay_groups", o.Company, null, Ct))["id"]!;
        var period = (Guid)(await _h.RowAsync("hrm.pay_periods", o.Company, new Dictionary<string, object?> { ["pay_group_id"] = group, ["start_date"] = start, ["end_date"] = end, ["cut_off_date"] = end }, Ct))["id"]!;
        await _h.RowAsync("hrm.attendance_periods", o.Company, new Dictionary<string, object?> { ["pay_group_id"] = group, ["pay_period_id"] = period, ["period_start"] = start, ["period_end"] = end, ["status"] = "open" }, Ct);
        await _h.ExecAsync("update hrm.employment_assignments set pay_group_id = $2 where employment_id = $1", Ct, s.Employment, group);
        await _h.ExecAsync("update hrm.attendance_periods set status = 'locked', locked_at = now(), lock_kind = 'manual', locked_by = created_by where pay_period_id = $1", Ct, period);
    }
}
