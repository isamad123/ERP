#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;

namespace Erp.IntegrationTests.Employments;

/// <summary>
/// What the review of G4 found (R-3710 to R-3716), each with the shipped roles through the real API: one's own request in one's own words whatever other rights one holds; a request that outlived its sign-in;
/// nobody decides a change of their own account; nothing starts on a day that is over.
/// </summary>
public sealed partial class OwnBankAccountTests
{
    private async Task RoleToAsync(Guid user, string role) =>
        await _h.AssignAsync(user, await _h.ScalarAsync<Guid>("select id from iam.roles where code = $1", Ct, role), null, _h.Today.AddDays(-1), null, Ct);

    private Task<Answer> PendingAsync(Guid user) => _h.GetAsync(user, "/api/iam/maker-checker-requests/pending", Ct);

    private async Task<string> MineCardAsync(Guid user, Guid request) =>
        (await PendingAsync(user)).Json.GetProperty("mine").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == request).GetProperty("details").ToString();

    private Task<Answer> HrChangeAsync(Guid by, Guid employment, params object[] changes) =>
        _h.PostAsync(by, $"/api/hrm/employments/{employment}/bank-accounts", new { changes, reason = "x", duplicates = "review" }, Ct);

    /// <summary>The employment of somebody else becomes a second one of the same person; it keeps no sign-in of its own.</summary>
    private Task SecondOfAsync(Guid employment, Guid first) =>
        _h.ExecAsync("update hrm.employments set person_id = (select person_id from hrm.employments where id = $2), user_ref = null, is_primary = false where id = $1", Ct, employment, first);

    [Theory]
    [InlineData("payroll_manager")]
    [InlineData("finance_approver")]
    [InlineData("hr_admin")]
    [Trait("Requirement", "FR-HRM-EMP-18")]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    public async Task G4_R_3710_FR_HRM_EMP_18_whatever_other_rights_the_person_holds_their_own_request_never_tells_that_somebody_else_has_the_account(string role)
    {
        var r = await SetUpAsync();
        await RoleToAsync(r.User, role);
        var iban = NewIban();
        var request = await AskAsync(r.User, Add(iban));
        var alone = await MineCardAsync(r.User, request);
        Assert.Contains("Ayesha Khan", alone, StringComparison.Ordinal); // what they typed themselves
        Assert.Contains("****" + iban[^4..], alone, StringComparison.Ordinal);

        var (other, _) = await r.Org.HireAsync("employee");
        Assert.Equal(HttpStatusCode.OK, (await HrChangeAsync(r.Hr, other, Add(iban))).Status);
        Assert.Equal(alone, await MineCardAsync(r.User, request));
        var pending = (await PendingAsync(r.User)).Json; // an HR administrator also decides the requests of others, whose cards may say it
        Assert.DoesNotContain(pending.EnumerateObject().Where(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.Array).SelectMany(p => p.Value.EnumerateArray()), c =>
            c.ValueKind == System.Text.Json.JsonValueKind.Object && c.TryGetProperty("id", out var id) && id.GetGuid() == request && c.ToString().Contains("same_account", StringComparison.Ordinal));
        Assert.Contains("same_account", (await CardAsync(r.Hr, request)).ToString(), StringComparison.Ordinal); // whoever decides reads it
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    [Trait("Requirement", "FR-KRN-IAM-14")]
    public async Task G4_R_3711_FR_HRM_MOB_62_a_request_does_not_outlive_the_sign_in_it_came_from()
    {
        var r = await SetUpAsync();
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DispatchAsync(rig);
        var request = await AskAsync(r.User, Add(NewIban()));

        // HR links the employee to another sign-in: what the earlier one asked for cannot be approved any more, and the card says why.
        var now = await _h.UserAsync(Ct, null, "employee");
        await _h.ExecAsync("update hrm.employments set user_ref = $2 where id = $1", Ct, r.Employment, now);
        var card = await CardAsync(r.Hr, request);
        Assert.Equal((false, "errors.hrm.bank_account.own_sign_in_ended"), (card.GetProperty("canApprove").GetBoolean(), card.GetProperty("approveProblem").GetString()));
        Assert.Equal("errors.hrm.bank_account.own_sign_in_ended", Title(await DecideAsync(r.Hr, request, "approve", "ok")));
        Assert.Equal(0L, await AccountsAsync(r.Employment));

        // The person does not see it on their page, is not blocked by it and is told when it is refused; the earlier sign-in is not.
        Assert.Equal(JsonValueKind.Null, (await MineAsync(now)).GetProperty("request").ValueKind);
        var own = await AskAsync(now, Add(NewIban()));
        Assert.Equal(own, (await MineAsync(now)).GetProperty("request").GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(now, $"{Ask}/{request}/withdraw", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, request, "reject", "not the employee")).Status);
        await DispatchAsync(rig);
        Task<long> Told(Guid user, string code) => _h.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = $2", Ct, user, code);
        Assert.Equal((1L, 0L, 0L, 0L), (await Told(now, "hrm.bank_account.earlier_refused"), await Told(now, "hrm.bank_account.own_refused"),
            await Told(r.User, "hrm.bank_account.own_refused"), await Told(r.User, "hrm.bank_account.earlier_refused")));

        // An account that was switched off, or whose last day is over, asks for nothing either.
        await _h.ExecAsync("update iam.users set access_valid_to = $2 where id = $1", Ct, now, r.Org.Today.AddDays(-2));
        Assert.Equal("errors.hrm.bank_account.own_sign_in_ended", Title(await DecideAsync(r.Hr, own, "approve", "ok")));
        await _h.ExecAsync("update iam.users set access_valid_to = null, status = 'disabled' where id = $1", Ct, now);
        Assert.Equal("errors.hrm.bank_account.own_sign_in_ended", Title(await DecideAsync(r.Hr, own, "approve", "ok")));
        await _h.ExecAsync("update iam.users set status = 'active' where id = $1", Ct, now);
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, own, "approve", "ok")).Status);
        Assert.Equal(1L, await AccountsAsync(r.Employment));
    }

    [Fact]
    [Trait("Requirement", "FR-XM-32")]
    [Trait("Requirement", "FR-HRM-EMP-06")]
    public async Task G4_R_3712_FR_XM_32_nobody_changes_or_decides_a_change_of_their_own_account_whichever_employment_it_is()
    {
        // HR's changes apply at once in this company: one's own never.
        var r = await SetUpAsync();
        await RoleToAsync(r.User, "hr_admin");
        var refused = await HrChangeAsync(r.User, r.Employment, Add(NewIban()));
        Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.bank_account.own_change"), (refused.Status, Title(refused)));
        var (second, _) = await r.Org.HireAsync("employee");
        await SecondOfAsync(second, r.Employment);
        Assert.Equal("errors.hrm.bank_account.own_change", Title(await HrChangeAsync(r.User, second, Add(NewIban()))));
        Assert.Equal(0L, await AccountsAsync(r.Employment) + await AccountsAsync(second));
        Task<Answer> List(Guid by, Guid employment) => _h.GetAsync(by, $"/api/hrm/employments/{employment}/bank-accounts", Ct);
        Assert.True((await List(r.User, r.Employment)).Json.GetProperty("own").GetBoolean() && (await List(r.User, second)).Json.GetProperty("own").GetBoolean());
        Assert.False((await List(r.Hr, r.Employment)).Json.GetProperty("own").GetBoolean());

        // Where a second person is asked for, it is not the person either, neither for yes nor for no.
        await SettingAsync(r.Org.Company, "hrm.bank_accounts.requires_approval", true);
        foreach (var employment in new[] { r.Employment, second })
        {
            var held = await HrChangeAsync(r.Hr, employment, Add(NewIban()));
            Assert.Equal(HttpStatusCode.Accepted, held.Status);
            var request = held.Json.GetProperty("requestId").GetGuid();
            foreach (var decision in new[] { "approve", "reject" })
            {
                var mine = await DecideAsync(r.User, request, decision, "me");
                Assert.Equal((HttpStatusCode.Forbidden, "errors.hrm.bank_account.own_account"), (mine.Status, Title(mine)));
            }

            Assert.Equal(HttpStatusCode.OK, (await DecideAsync(await _h.UserAsync(Ct, null, "hr_admin"), request, "approve", "checked")).Status);
            Assert.Equal(1L, await AccountsAsync(employment));
        }
    }

    [Fact]
    [Trait("Requirement", "FR-KRN-IAM-14")]
    [Trait("Requirement", "GHR-02")]
    public async Task G4_R_3712_GHR_02_what_a_waiting_change_would_write_is_in_no_generated_answer()
    {
        var r = await SetUpAsync();
        var iban = NewIban();
        var request = await AskAsync(r.User, Add(iban));
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        foreach (var path in new[] { $"/api/iam/maker-checker-requests/{request}", "/api/iam/maker-checker-requests/?limit=200" })
        {
            var read = await _h.GetAsync(admin, path, Ct);
            Assert.Equal(HttpStatusCode.OK, read.Status);
            Assert.Contains(request.ToString(), read.Body, StringComparison.Ordinal);
            foreach (var part in new[] { "payload", "Ayesha", "\"" + iban[^4..] + "\"", "splitKind", "ibanHmac" })
            {
                Assert.DoesNotContain(part, read.Body, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    public async Task G4_R_3713_FR_HRM_MOB_62_an_account_that_has_ended_stays_ended_and_a_last_day_never_moves_back()
    {
        var r = await SetUpAsync();
        var (over, soon) = (NewIban(), NewIban());
        Assert.Equal(HttpStatusCode.OK, (await HrChangeAsync(r.Hr, r.Employment, Add(NewIban(), from: r.Org.Today.AddDays(-90)), Add(over, "percent", 40m, r.Org.Today.AddDays(-90)), Add(soon, "percent", 5m, r.Org.Today.AddDays(-90)))).Status);
        async Task<(Guid Id, long Version)> RowAsync(string kind, decimal? value) => (
            await _h.ScalarAsync<Guid>("select id from hrm.employee_bank_accounts where employment_id = $1 and split_kind = $2 and split_value is not distinct from $3::numeric", Ct, r.Employment, kind, value),
            await _h.ScalarAsync<long>("select row_version from hrm.employee_bank_accounts where employment_id = $1 and split_kind = $2 and split_value is not distinct from $3::numeric", Ct, r.Employment, kind, value));
        object End((Guid Id, long Version) row, int days) => new { action = "end", id = row.Id, rowVersion = row.Version, validTo = ReportOrg.Iso(r.Org.Today.AddDays(days)) };
        Assert.Equal(HttpStatusCode.OK, (await HrChangeAsync(r.Hr, r.Employment, End(await RowAsync("percent", 40m), -60), End(await RowAsync("percent", 5m), 10))).Status);

        Task<Answer> Try(object change) => _h.PostAsync(r.User, Ask, new { changes = new[] { change } }, Ct);
        var ended = await RowAsync("percent", 40m);
        Assert.Equal("errors.hrm.bank_account.own_from_today", FieldError(await Try(End(ended, 5)), "changes[0].validTo"));
        Assert.Equal("errors.hrm.bank_account.own_from_today", FieldError(await Try(new { action = "change", id = ended.Id, rowVersion = ended.Version, accountTitle = "A" }), "changes[0].effectiveFrom"));
        Assert.Equal("errors.hrm.bank_account.own_ends_earlier", FieldError(await Try(End(await RowAsync("percent", 5m), 20)), "changes[0].validTo"));
        Assert.Equal(HttpStatusCode.Accepted, (await Try(End(await RowAsync("percent", 5m), 4))).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    [Trait("Requirement", "FR-HRM-EMP-06")]
    public async Task G4_R_3715_FR_HRM_EMP_06_a_request_approved_late_starts_on_the_day_of_the_approval_and_leaves_the_days_before()
    {
        var r = await SetUpAsync();
        var asked = DateOnly.Parse((await MineAsync(r.User)).GetProperty("firstDay").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(HttpStatusCode.OK, (await HrChangeAsync(r.Hr, r.Employment, Add(NewIban(), from: asked))).Status);
        var row = (await MineAsync(r.User)).GetProperty("items")[0];
        var (id, rowVersion) = (row.GetProperty("id").GetGuid(), row.GetProperty("rowVersion").GetInt64());

        // The account started this very day, so the request would write over it; three days later it has been in use.
        var request = await AskAsync(r.User, new { action = "change", id, rowVersion, effectiveFrom = ReportOrg.Iso(asked), accountTitle = "New Title" });
        Assert.DoesNotContain("day.moved", (await CardAsync(r.Hr, request)).ToString(), StringComparison.Ordinal);
        Assert.Contains("hrm.bank_account.older_pay", (await CardAsync(r.Hr, request)).ToString(), StringComparison.Ordinal); // R-3717
        _h.Clock.Advance(TimeSpan.FromDays(3));
        var late = asked.AddDays(3);
        var card = await CardAsync(r.Hr, request);
        Assert.Equal("hrm.bank_account.day.moved", Detail(card, "hrm.bank_account.detail.day"));
        Assert.Contains(card.GetProperty("details").EnumerateArray(), d => d.GetProperty("label").GetString() == "changes.detail.from" && d.GetProperty("date").GetString() == ReportOrg.Iso(late));
        Assert.True(card.GetProperty("canApprove").GetBoolean(), card.ToString());
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, request, "approve", "ok")).Status);
        Assert.Equal("Ayesha Khan", await _h.ScalarAsync<string>("select account_title from hrm.employee_bank_accounts where id = $1 and valid_from = $2 and valid_to = $3", Ct, id, asked, late));
        Assert.Equal("New Title", await _h.ScalarAsync<string>("select account_title from hrm.employee_bank_accounts where employment_id = $1 and valid_from = $2 and valid_to is null", Ct, r.Employment, late));
        Assert.Equal(ReportOrg.Iso(late), (await MineAsync(r.User)).GetProperty("request").GetProperty("changes")[0].GetProperty("from").GetString()); // the page says from when it counts

        // Only for days that are over by now: nothing is left to approve, HR refuses it.
        var few = await AskAsync(r.User, new { action = "add", paymentMode = "cash", splitKind = "percent", splitValue = 5m, validFrom = ReportOrg.Iso(late), validTo = ReportOrg.Iso(late.AddDays(2)) });
        _h.Clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal("errors.hrm.bank_account.own_days_over", Title(await DecideAsync(r.Hr, few, "approve", "ok")));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, few, "reject", "over")).Status);
    }
}
