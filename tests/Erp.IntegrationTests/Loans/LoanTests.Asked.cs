using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Loans;

/// <summary>Part G29 (lines A31, B129 and B135; R-3933, R-3934, R-3939): one's own loan with its amounts, the application for whoever is asked to decide it, and the names of a page of loans.</summary>
public sealed partial class LoanTests
{
    private Task<long> SeenAsync(Guid user, string resource, Guid loan) =>
        _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = $2 and entity_id = $3 and action = 'view'", Ct, user, resource, loan);

    [Fact]
    [Trait("Requirement", "FR-HRM-LON-03")]
    [Trait("Requirement", "GHR-06")]
    public async Task G29_A31_FR_HRM_LON_03_GHR_06_a_borrower_sees_the_amounts_of_the_own_instalments_and_entries_and_nobody_elses()
    {
        var rig = await RigAsync();
        var type = await TypeAsync(rig);
        var (staff, other) = (await StaffAsync(rig, Today.AddYears(-2)), await StaffAsync(rig, Today.AddYears(-2)));
        var loan = await ApplyAndApproveAsync(rig, staff, type, 12_000m, 3);
        await DisburseAsync(rig, loan);
        var theirs = await ApplyAndApproveAsync(rig, other, type, 9_000m, 3);
        await DisburseAsync(rig, theirs);

        var mine = await _h.GetAsync(staff.User, $"{Loans}/{loan}/detail", Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        Assert.Equal((12_000m, 12_000m), (mine.Json.GetProperty("principal").GetDecimal(), mine.Json.GetProperty("balance").GetDecimal()));
        Assert.Equal([4_000m, 4_000m, 4_000m], mine.Json.GetProperty("schedule").EnumerateArray().Select(i => i.GetProperty("principalAmount").GetDecimal()));
        Assert.All(mine.Json.GetProperty("schedule").EnumerateArray(), i => Assert.Equal(0m, i.GetProperty("interestAmount").GetDecimal()));
        Assert.Equal(12_000m, Assert.Single(mine.Json.GetProperty("ledger").EnumerateArray()).GetProperty("amount").GetDecimal());
        WebAnswers.Same("loan-own", mine.Json, "status", "kind");
        foreach (var resource in new[] { "hrm.loans", "hrm.loan_installments", "hrm.loan_transactions" })
        {
            Assert.Equal(1L, await SeenAsync(staff.User, resource, loan));
        }

        // The phone's page of one's own pay says the balance too.
        var phone = await _h.GetAsync(staff.User, "/api/hrm/me/pay/summary", Ct);
        Assert.True(phone.Status == HttpStatusCode.OK, phone.Body);
        Assert.Equal(12_000m, Assert.Single(phone.Json.GetProperty("loans").EnumerateArray()).GetProperty("balance").GetDecimal());

        // The plain lists: the own rows with their amounts, no row of anybody else, whatever is asked for.
        foreach (var (route, field, rows) in new[] { ("/api/hrm/loan-installments", "principalAmount", 3), ("/api/hrm/loan-transactions", "amount", 1) })
        {
            var list = await _h.GetAsync(staff.User, route + "?limit=200", Ct);
            Assert.True(list.Status == HttpStatusCode.OK, list.Body);
            var items = list.Json.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal(rows, items.Count);
            Assert.All(items, i => Assert.Equal((loan, true), (i.GetProperty("loanId").GetGuid(), i.TryGetProperty(field, out _))));
            Assert.Equal(0, (await _h.GetAsync(staff.User, $"{route}?loanId={theirs}", Ct)).Json.GetProperty("items").GetArrayLength());
        }

        var foreign = await _h.ScalarAsync<Guid>("select id from hrm.loan_installments where loan_id = $1 and seq = 1", Ct, theirs);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(staff.User, $"/api/hrm/loan-installments/{foreign}", Ct)).Status);

        // The masked roles: finance reads everybody's as before, the line manager holds no right on them, also not over the direct team.
        Assert.Equal(3, (await _h.GetAsync(rig.Finance, $"/api/hrm/loan-installments?loanId={theirs}", Ct)).Json.GetProperty("items").GetArrayLength());
        var manager = await _h.UserAsync(Ct, null, "line_manager");
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, manager, staff.Manager);
        foreach (var route in new[] { "/api/hrm/loan-installments", "/api/hrm/loan-transactions", $"{Loans}/{loan}/detail" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(manager, route, Ct)).Status);
        }

        // HR reads the instalments without the class of salaries: rows, no amount, and nothing to log.
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(hr, $"{Loans}/{loan}/detail", Ct)).Status);
        Assert.Equal(0L, await SeenAsync(hr, "hrm.loan_installments", loan) + await SeenAsync(hr, "hrm.loans", loan));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-LON-02")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task G29_B129_FR_HRM_LON_02_the_manager_and_the_guarantor_see_reason_and_planned_instalments_while_it_is_theirs_to_decide_and_nothing_before_or_after()
    {
        var rig = await RigAsync();
        var type = await TypeAsync(rig, LoanParameters(new { requiresGuarantor = true }));
        var (staff, friend) = (await StaffAsync(rig, Today.AddYears(-2)), await StaffAsync(rig, Today.AddYears(-2)));
        var manager = await _h.UserAsync(Ct, null, "line_manager"); // the shipped role alone, without any right to loans
        await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, manager, staff.Manager);
        var body = new { loanTypeId = type, principal = 30_000m, installments = 4, startPeriodId = rig.Period.Id, guarantorEmploymentId = friend.Employment, reason = "A roof before the rains" };
        var asked = await _h.PostAsync(staff.User, Loans, body, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var loan = asked.Json.GetProperty("id").GetGuid();
        Task<Identity.Answer> PageAsync(Guid user) => _h.GetAsync(user, $"{Loans}/{loan}/detail", Ct);

        // The guarantor has not been asked yet.
        Assert.Equal(HttpStatusCode.NotFound, (await PageAsync(friend.User)).Status);

        var seen = await PageAsync(manager);
        Assert.True(seen.Status == HttpStatusCode.OK, seen.Body);
        Assert.Equal(("A roof before the rains", 30_000m), (seen.Json.GetProperty("reason").GetString(), seen.Json.GetProperty("principal").GetDecimal()));
        var planned = seen.Json.GetProperty("plannedSchedule").EnumerateArray().ToList();
        Assert.Equal([7_500m, 7_500m, 7_500m, 7_500m], planned.Select(i => i.GetProperty("total").GetDecimal()));
        Assert.Equal(rig.Period.Id, planned[0].GetProperty("payPeriodId").GetGuid());
        Assert.Equal((0, 0), (seen.Json.GetProperty("schedule").GetArrayLength(), seen.Json.GetProperty("ledger").GetArrayLength()));
        Assert.False(seen.Json.TryGetProperty("balance", out _));
        Assert.Equal(1L, await SeenAsync(manager, "hrm.loans", loan));
        WebAnswers.Same("loan-to-decide", seen.Json, "status", "kind");
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(manager, Loans, Ct)).Status); // no list of loans comes with it
        Assert.Equal(HttpStatusCode.Forbidden, (await PageAsync(await _h.UserAsync(Ct, null, "line_manager"))).Status); // another manager

        await ApproveTaskAsync(manager, loan);
        Assert.Equal(HttpStatusCode.Forbidden, (await PageAsync(manager)).Status);
        var consent = await PageAsync(friend.User);
        Assert.True(consent.Status == HttpStatusCode.OK, consent.Body);
        Assert.Equal(planned.Count, consent.Json.GetProperty("plannedSchedule").GetArrayLength());
        await ApproveTaskAsync(friend.User, loan);
        Assert.Equal(HttpStatusCode.NotFound, (await PageAsync(friend.User)).Status);

        // Finance reads loans anyway and sees the plan too; what is approved is exactly what everybody was shown.
        Assert.Equal(planned.Count, (await PageAsync(rig.Finance)).Json.GetProperty("plannedSchedule").GetArrayLength());
        await ApproveTaskAsync(rig.Finance, loan);
        var built = await PageAsync(rig.Finance);
        Assert.False(built.Json.TryGetProperty("plannedSchedule", out _));
        Assert.Equal(planned.Select(i => (i.GetProperty("payPeriodId").GetGuid(), i.GetProperty("principalAmount").GetDecimal())),
            built.Json.GetProperty("schedule").EnumerateArray().Select(i => (i.GetProperty("payPeriodId").GetGuid(), i.GetProperty("principalAmount").GetDecimal())));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-LON-02")]
    [Trait("Requirement", "GHR-06")]
    public async Task G29_B135_FR_HRM_LON_02_a_page_of_loans_names_people_by_the_readers_field_rules_and_the_kind_of_each_loan()
    {
        var rig = await RigAsync();
        var type = await TypeAsync(rig);
        var (a, b) = (await StaffAsync(rig, Today.AddYears(-2)), await StaffAsync(rig, Today.AddYears(-2)));
        var (one, two) = (await ApplyAndApproveAsync(rig, a, type, 12_000m, 3), await ApplyAndApproveAsync(rig, b, type, 6_000m, 3));
        var payroll = await _h.UserAsync(Ct, null, "payroll_manager"); // the shipped role reads names
        var route = $"{Loans}/people?ids={one}&ids={two}";
        var all = await _h.GetAsync(payroll, route, Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        var items = all.Json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetGuid());
        Assert.Equal(2, items.Count);
        var code = await _h.ScalarAsync<string>("select code from hrm.loan_types where id = $1", Ct, type);
        Assert.All(items.Values, i => Assert.Equal(code, i.GetProperty("loanType").GetProperty("code").GetString()));
        Assert.Equal(await _h.ScalarAsync<string>("select concat_ws(' ', p.first_name, p.middle_name, p.last_name) from hrm.employments e join hrm.persons p on p.id = e.person_id where e.id = $1", Ct, a.Employment), items[one].GetProperty("name").GetString());
        WebAnswers.Same("loan-people", all.Json);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.access_log where actor_user_id = $1 and entity_type = 'hrm.persons'", Ct, payroll) > 0);

        // A borrower gets the own row only; a role that may read loans and no names gets the numbers; without a right to loans there is no answer.
        Assert.Equal(one, Assert.Single((await _h.GetAsync(a.User, route, Ct)).Json.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        var blind = await _h.UserAsync(Ct);
        await _h.AssignAsync(blind, await _h.RoleAsync(Ct, ["hrm.loans.read"], [("*", "all")]), null, Today.AddDays(-1), null, Ct);
        Assert.All((await _h.GetAsync(blind, route, Ct)).Json.GetProperty("items").EnumerateArray(), i => Assert.Equal((JsonValueKind.Null, JsonValueKind.String), (i.GetProperty("name").ValueKind, i.GetProperty("employeeNo").ValueKind)));
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(await _h.UserAsync(Ct, null, "line_manager"), route, Ct)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _h.GetAsync(payroll, $"{Loans}/people?" + string.Join('&', Enumerable.Range(0, 101).Select(_ => $"ids={Guid.CreateVersion7()}")), Ct)).Status);
    }
}
