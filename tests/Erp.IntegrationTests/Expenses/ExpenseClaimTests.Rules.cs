#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Identity;

namespace Erp.IntegrationTests.Expenses;

/// <summary>
/// Who acts on money that is asked for (X3, CR-263; R-3349, R-3354, R-3355), with the shipped roles: the running step alone sets the amounts of a claim and the advance of a trip; who approved an advance does
/// not record its payout; an approved claim whose salary does not come is paid another way, never by the claimant; the receipts of a claim stay with the person it is for.
/// </summary>
public sealed partial class ExpenseClaimTests
{
    private const string Trips = "/api/hrm/travel-requests";

    /// <summary>A line manager with a team of one, and a claim of that person that waits for the manager.</summary>
    private async Task<(Guid Manager, Guid User, Answer Claim, Guid Id, Guid Line)> ForManagerAsync(Org o, decimal amount = 100m)
    {
        var (managerEmployment, manager) = await HireAsync(o, role: "line_manager");
        var (_, user) = await HireAsync(o, manager: managerEmployment);
        var claim = await ClaimAsync(user!.Value, [Line(await CategoryAsync(o, Code("RU")), Today.AddDays(-3), amount, o.Currency)], submit: true);
        Assert.True(claim.Status == HttpStatusCode.Accepted, claim.Body);
        var id = claim.Json.GetProperty("id").GetGuid();
        return (manager!.Value, user.Value, claim, id, await _h.ScalarAsync<Guid>("select id from hrm.expense_claim_lines where claim_id = $1", Ct, id));
    }

    [Fact]
    public async Task X3_FR_HRM_EXP_03_FR_XM_32_only_the_person_the_running_step_asks_sets_the_approved_amounts()
    {
        var o = await OrgAsync();
        var (manager, _, claim, id, line) = await ForManagerAsync(o);
        object Decision(decimal amount) => new { decisions = new[] { new { lineId = line, approvedAmount = amount, reason = "test" } } };
        foreach (var other in new[] { o.Approver, o.Finance, o.Hr })
        {
            var refused = await _h.PostAsync(other, $"{Claims}/{id}/line-decisions", Decision(1m), Ct);
            Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.expense.not_your_step"), (refused.Status, refused.Text("title")));
            Assert.False((await DetailAsync(other, id)).GetProperty("canDecide").GetBoolean());
        }

        Assert.True((await DetailAsync(manager, id)).GetProperty("canDecide").GetBoolean());
        var decided = await _h.PostAsync(manager, $"{Claims}/{id}/line-decisions", Decision(80m), Ct);
        Assert.True(decided.Status == HttpStatusCode.OK, decided.Body);
        var approved = await _h.PostAsync(manager, $"/api/wf/tasks/{await TaskOfAsync(claim)}/approve", new { comment = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
        Assert.Equal(80m, await _h.ScalarAsync<decimal>("select approved_total from hrm.expense_claims where id = $1", Ct, id));
    }

    [Fact]
    public async Task X3_FR_HRM_EXP_04_FR_XM_32_who_approves_or_sets_an_advance_is_not_who_records_its_payout()
    {
        var o = await OrgAsync();
        var (managerEmployment, manager) = await HireAsync(o, role: "line_manager");
        var (_, user) = await HireAsync(o, manager: managerEmployment);
        var made = await _h.PostAsync(user!.Value, Trips, new
        {
            purpose = "Client visit", startDate = Iso(Today.AddDays(2)), endDate = Iso(Today.AddDays(5)), estimatedCost = 900m, advanceRequested = 600m, submit = true,
            legs = new[] { new { fromPlace = "Lahore", toPlace = "Karachi", travelOn = Iso(Today.AddDays(2)), mode = "air" } },
        }, Ct);
        Assert.True(made.Status == HttpStatusCode.Accepted, made.Body);
        var trip = made.Json.GetProperty("id").GetGuid();

        // While the line manager is asked, nobody else sets the advance.
        foreach (var other in new[] { o.Approver, o.Finance })
        {
            var refused = await _h.PostAsync(other, $"{Trips}/{trip}/advance-decision", new { amount = 1m }, Ct);
            Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.travel.not_your_step"), (refused.Status, refused.Text("title")));
        }

        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(manager!.Value, $"/api/wf/tasks/{await TaskOfAsync(made)}/approve", new { comment = "ok" }, Ct)).Status);
        var set = await _h.PostAsync(o.Finance, $"{Trips}/{trip}/advance-decision", new { amount = 500m }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
        var approver = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(approver, $"/api/wf/tasks/{await TaskOfAsync(made)}/approve", new { comment = "ok" }, Ct)).Status);

        // One set the amount, one approved it, one approved the trip (with the right to settle since then): none of them records the payout.
        await _h.AssignAsync(manager.Value, await _h.RoleAsync(Ct, ["hrm.travel_requests.settle", "hrm.travel_requests.read"], [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        foreach (var part in new[] { o.Finance, approver, manager.Value })
        {
            Assert.False((await _h.GetAsync(part, $"{Trips}/{trip}/details", Ct)).Json.GetProperty("canPayOut").GetBoolean());
            var refused = await EntryAsync(part, trip, "paid", 500m);
            Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.travel.approver_pays"), (refused.Status, refused.Text("title")));
        }

        var payer = await _h.UserAsync(Ct, null, "payroll_manager");
        var page = (await _h.GetAsync(payer, $"{Trips}/{trip}/details", Ct)).Json;
        Assert.True(page.GetProperty("canPayOut").GetBoolean());
        Web.WebAnswers.Same("travel-request-to-pay", page, "status", "mode", "kind"); // the page is tested with this very answer (R-3441)
        var paid = await EntryAsync(payer, trip, "paid", 500m);
        Assert.True(paid.Status == HttpStatusCode.OK, paid.Body);
        Assert.Equal(HttpStatusCode.OK, (await EntryAsync(approver, trip, "returned", 200m)).Status); // money that comes back may be recorded by either
    }

    [Fact]
    public async Task X3_FR_HRM_EXP_05_FR_HRM_EXP_06_an_approved_claim_whose_salary_does_not_come_is_paid_another_way_once_and_never_by_the_claimant()
    {
        var o = await OrgAsync();
        var (employment, user) = await HireAsync(o, role: "payroll_manager");
        await _h.AssignAsync(user!.Value, await _h.RoleAsync(Ct, ["hrm.expense_claims.create"], [("*", "own")]), null, _h.Today.AddDays(-1), null, Ct);
        var category = await CategoryAsync(o, Code("MV"));
        var (claim, _) = await ApprovedClaimAsync(o, user.Value, category, 100m, Today.AddDays(-3));
        var url = $"{Claims}/{claim}/payment";
        var first = await _h.ScalarAsync<Guid>("select pay_period_id from hrm.expense_claims where id = $1", Ct, claim);
        Assert.Equal(100m, await PendingAsync(claim));

        // The claimant does not, whatever role they hold; HR without the right finds nothing to press; a reason and a known way are needed.
        var own = await _h.PostAsync(user.Value, url, new { way = "payment_run", reason = "mine" }, Ct);
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.expense.own_claim"), (own.Status, own.Text("title")));
        Assert.False((await DetailAsync(user.Value, claim)).TryGetProperty("canMovePayment", out var offered) && offered.GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(await _h.UserAsync(Ct, null, "line_manager"), url, new { way = "payment_run", reason = "x" }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Finance, url, new { way = "payment_run", reason = " " }, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.PostAsync(o.Finance, url, new { way = "cash", reason = "x" }, Ct)).Status);

        // The next open month: the waiting input is cancelled and a new one written for the same amount.
        Assert.True((await DetailAsync(o.Finance, claim)).GetProperty("canMovePayment").GetBoolean());
        var later = await _h.PostAsync(o.Finance, url, new { way = "next_salary", reason = "TEST unpaid leave this month" }, Ct);
        Assert.True(later.Status == HttpStatusCode.OK, later.Body);
        Assert.Equal((100m, 1L, 1L), (await PendingAsync(claim), await CountAsync("select count(*) from hrm.pay_inputs where source_id = $1 and status = 'cancelled'", claim), await CountAsync("select count(*) from hrm.pay_inputs where source_id = $1 and status = 'pending'", claim)));
        Assert.True(await _h.ScalarAsync<bool>("select n.start_date > f.start_date from hrm.expense_claims c join hrm.pay_periods n on n.id = c.pay_period_id join hrm.pay_periods f on f.id = $2 where c.id = $1", Ct, claim, first));

        // Asked again it moves on, never back to the month it came from (R-3904): there is a later month, or it is refused and stays.
        var second = await _h.ScalarAsync<Guid>("select pay_period_id from hrm.expense_claims where id = $1", Ct, claim);
        var on = await _h.PostAsync(o.Finance, url, new { way = "next_salary", reason = "TEST unpaid leave next month too" }, Ct);
        Assert.True(on.Status is HttpStatusCode.OK || on.Text("title") == "errors.hrm.expense.no_open_period", on.Body);
        Assert.True(await _h.ScalarAsync<bool>("select case when $3 then n.start_date > f.start_date else n.id = f.id end from hrm.expense_claims c join hrm.pay_periods n on n.id = c.pay_period_id join hrm.pay_periods f on f.id = $2 where c.id = $1", Ct, claim, second, on.Status == HttpStatusCode.OK));
        Assert.Equal(1L, await CountAsync("select count(*) from hrm.pay_inputs where source_id = $1 and status = 'pending'", claim));

        // The page of whoever pays is tested with this very answer (R-3441).
        Web.WebAnswers.Same("expense-claim-to-move", await DetailAsync(o.Finance, claim), "status", "reimburseVia", "paymentStatus");

        // A payment run: the payroll input goes and the claim waits for a run, which then has it; it is not moved again.
        var batch = await _h.PostAsync(o.Finance, url, new { way = "payment_run", reason = "TEST no salary at all" }, Ct);
        Assert.True(batch.Status == HttpStatusCode.OK, batch.Body);
        Assert.Equal((0m, "payment_batch"), (await PendingAsync(claim), await _h.ScalarAsync<string>("select reimburse_via from hrm.expense_claims where id = $1", Ct, claim)));
        var (payer, period) = await PayerAsync(o);
        var run = await _h.PostAsync(payer, "/api/hrm/pay-runs", new { payGroupId = o.PayGroup, payPeriodId = period, kind = "expense_payment", claimIds = new[] { claim } }, Ct);
        Assert.True(run.Status == HttpStatusCode.Created, run.Body);
        Assert.Equal(100m, await PendingAsync(claim));
        var again = await _h.PostAsync(o.Finance, url, new { way = "next_salary", reason = "again" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.expense.not_waiting_for_salary"), (again.Status, again.Text("title")));

        // Who, when and why stand on the claim; the claimant is not told the reason.
        Assert.Equal((o.Finance, "TEST no salary at all"), (await _h.ScalarAsync<Guid>("select payment_moved_by from hrm.expense_claims where id = $1", Ct, claim), await _h.ScalarAsync<string>("select payment_move_reason from hrm.expense_claims where id = $1", Ct, claim)));
        Assert.Contains("TEST no salary at all", (await _h.GetAsync(o.Finance, $"{Claims}/{claim}/detail", Ct)).Body, StringComparison.Ordinal);
        Assert.DoesNotContain("TEST no salary at all", (await _h.GetAsync(user.Value, $"{Claims}/{claim}/detail", Ct)).Body, StringComparison.Ordinal);

        // A claim a salary run has already used stays with that run; one of a leaver has no next salary.
        var (used, _) = await ApprovedClaimAsync(o, user.Value, category, 40m, Today.AddDays(-3));
        await _h.ExecAsync("update hrm.pay_inputs set status = 'consumed', consumed_by_run_id = $2 where source_id = $1", Ct, used, run.Json.GetProperty("id").GetGuid());
        var taken = await _h.PostAsync(o.Finance, $"{Claims}/{used}/payment", new { way = "payment_run", reason = "x" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.expense.in_a_run"), (taken.Status, taken.Text("title")));
        var (last, _) = await ApprovedClaimAsync(o, user.Value, category, 30m, Today.AddDays(-3));
        await _h.ExecAsync("update hrm.employments set separation_date = $2 where id = $1", Ct, employment, Today);
        var none = await _h.PostAsync(o.Finance, $"{Claims}/{last}/payment", new { way = "next_salary", reason = "x" }, Ct);
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.expense.left_before_next_salary"), (none.Status, none.Text("title")));
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(o.Finance, $"{Claims}/{last}/payment", new { way = "payment_run", reason = "TEST left" }, Ct)).Status);
    }

    [Fact]
    public async Task X3_FR_KRN_DOC_01_FR_HRM_EXP_02_the_receipts_of_a_claim_made_for_somebody_else_stay_with_the_person_and_nobody_removes_another_persons_file()
    {
        var o = await OrgAsync();
        var (managerEmployment, maker) = await HireAsync(o, role: "hr_admin");
        var (employment, user) = await HireAsync(o, manager: managerEmployment);
        var (second, _) = await HireAsync(o, withUser: false);
        await _h.ExecAsync("update hrm.employments set is_primary = false, person_id = (select person_id from hrm.employments where id = $1) where id = $2", Ct, employment, second);
        var category = await CategoryAsync(o, Code("RC"));

        // Made for the person's second employment, which has no sign-in of its own.
        var made = await ClaimAsync(maker!.Value, [Line(category, Today.AddDays(-2), 20m, o.Currency)], employment: second);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        var id = made.Json.GetProperty("id").GetGuid();
        var file = await ReceiptAsync(maker.Value, id, "made-by-hr");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user!.Value, $"{Attachments}/{file}/content", Ct)).Status);
        Assert.NotEqual(HttpStatusCode.NoContent, (await _h.DeleteAsync(user.Value, $"{Attachments}/{file}", Ct)).Status); // somebody else's paper
        Assert.Equal(0L, await CountAsync("select count(*) from doc.files where id = $1 and status = 'deleted'", file));

        // The maker loses the role that let them enter claims for others: their papers of this person's claim are no longer theirs to open or remove.
        await _h.ExecAsync("delete from iam.user_roles where user_id = $1", Ct, maker.Value);
        await _h.AssignAsync(maker.Value, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(maker.Value, $"{Attachments}/{file}/content", Ct)).Status);
        Assert.NotEqual(HttpStatusCode.NoContent, (await _h.DeleteAsync(maker.Value, $"{Attachments}/{file}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user.Value, $"{Attachments}/{file}/content", Ct)).Status);
    }

    [Fact]
    public async Task X3_FR_HRM_EXP_08_a_trip_made_for_somebody_else_is_the_maker_s_while_it_waits_and_they_could_still_make_one()
    {
        var o = await OrgAsync();
        var (employment, user) = await HireAsync(o);
        async Task<Guid> MakerAsync()
        {
            var maker = await _h.UserAsync(Ct, null, "employee");
            await _h.AssignAsync(maker, await _h.RoleAsync(Ct, ["hrm.travel_requests.create"], [("*", "all")]), null, _h.Today.AddDays(-1), null, Ct);
            return maker;
        }

        async Task<Guid> MadeAsync(Guid by)
        {
            var made = await _h.PostAsync(by, Trips, new
            {
                employmentId = employment, purpose = "TEST Client visit", startDate = Iso(Today.AddDays(3)), endDate = Iso(Today.AddDays(5)), estimatedCost = 2000m, advanceRequested = 900m, submit = false,
                legs = new[] { new { fromPlace = "Lahore", toPlace = "Karachi", travelOn = Iso(Today.AddDays(3)), mode = "air" } },
            }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            return made.Json.GetProperty("id").GetGuid();
        }

        var maker = await MakerAsync();
        var trip = await MadeAsync(maker);
        var page = await _h.GetAsync(maker, $"{Trips}/{trip}/details", Ct);
        Assert.True(page.Json.GetProperty("canEdit").GetBoolean() && !page.Json.GetProperty("amountsHidden").GetBoolean(), page.Body);

        // Without the role that let them make trips for others it is no longer theirs; the person keeps it.
        await _h.ExecAsync("delete from iam.user_roles where user_id = $1", Ct, maker);
        await _h.AssignAsync(maker, await _h.RoleIdAsync("employee", Ct), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(maker, $"{Trips}/{trip}/details", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user!.Value, $"{Trips}/{trip}/details", Ct)).Status);

        // Once it is decided it is the person's as well.
        var other = await MakerAsync();
        var decided = await MadeAsync(other);
        await _h.ExecAsync("update hrm.travel_requests set status = 'cancelled' where id = $1", Ct, decided);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(other, $"{Trips}/{decided}/details", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user.Value, $"{Trips}/{decided}/details", Ct)).Status);
    }
}
