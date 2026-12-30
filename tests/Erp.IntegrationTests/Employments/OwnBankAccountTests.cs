#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Employments;

/// <summary>
/// An employee asks for a change of their own payment accounts (slice G4, CR-250, R-3620 to R-3625; FR-HRM-MOB-62, FR-HRM-EMP-06, FR-HRM-EMP-18, FR-XM-32, FR-KRN-IAM-14, FR-HRM-ONB-10) with the
/// shipped roles, through the real API, the real maker-checker and a real PostgreSQL: always held, also where HR's own changes are not; never decided by the person; nothing told about anybody
/// else with the same account; taken back while it waits; answered in the person's page and by a notice.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class OwnBankAccountTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Mine = "/api/hrm/me/bank-accounts";
    private const string Ask = Mine + "/requests";
    private AccessHarness _h = null!;
    private Guid _bank;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
        await using var owner = await _h.OwnerAsync(null, Ct);
        await AccessHarness.ExecAsync(owner, """
            insert into ref.banks (id, code, name_i18n, country_code, created_at, created_by, updated_at, updated_by)
            values ($1, 'OWNBANK', '{"en":"Own Bank"}', 'PK', now(), $2, now(), $2) on conflict do nothing
            """, Ct, Guid.CreateVersion7(), BaselineSeed.SystemUserId);
        _bank = await AccessHarness.ScalarAsync<Guid>(owner, "select id from ref.banks where code = 'OWNBANK'", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed record Rig(ReportOrg Org, Guid Hr, Guid Employment, Guid User);

    private async Task<Rig> SetUpAsync(bool hrNeedsApproval = false)
    {
        var o = await ReportOrg.CreateAsync(_h, withPolicy: false);
        if (!hrNeedsApproval)
        {
            await SettingAsync(o.Company, "hrm.bank_accounts.requires_approval", false);
        }

        var (employment, user) = await o.HireAsync("employee");
        return new Rig(o, await _h.UserAsync(Ct, null, "hr_admin"), employment, user);
    }

    private async Task SettingAsync(Guid company, string key, object value)
    {
        var set = await _h.PutAsync(await _h.UserAsync(Ct, null, "tenant_admin"), "/api/cfg/settings/" + key, new { layer = "company", scopeId = company, value, reason = "test" }, Ct);
        if (set.Status == HttpStatusCode.Accepted)
        {
            var second = await _h.UserAsync(Ct, null, "tenant_admin");
            Assert.Equal(HttpStatusCode.OK, (await DecideAsync(second, set.Json.GetProperty("requestId").GetGuid(), "approve", "agreed")).Status);
            return;
        }

        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    private Task<Answer> DecideAsync(Guid user, Guid request, string decision, string reason) =>
        _h.PostAsync(user, $"/api/iam/maker-checker-requests/{request}/{decision}", new { reason }, Ct);

    /// <summary>A valid Pakistani IBAN of its own, so tests never share an account.</summary>
    private static string NewIban()
    {
        var bban = "MEZN" + string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('0' + Random.Shared.Next(10))));
        var digits = string.Concat((bban + "PK00").Select(ch => char.IsAsciiDigit(ch) ? ch.ToString() : (ch - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return $"PK{98 - (int)(System.Numerics.BigInteger.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) % 97):00}{bban}";
    }

    private object Add(string iban, string kind = "remainder", decimal? value = null, DateOnly? from = null) => new
    {
        action = "add", paymentMode = "bank_transfer", bankId = _bank, accountTitle = "Ayesha Khan", iban, splitKind = kind, splitValue = value, validFrom = from is { } d ? ReportOrg.Iso(d) : null,
    };

    private async Task<Guid> AskAsync(Guid user, params object[] changes)
    {
        _h.Clock.Advance(TimeSpan.FromSeconds(1)); // the clock of the tests stands still: two requests never carry the same moment
        var asked = await _h.PostAsync(user, Ask, new { changes, reason = "my new bank" }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        return asked.Json.GetProperty("requestId").GetGuid();
    }

    private async Task<JsonElement> MineAsync(Guid user)
    {
        var mine = await _h.GetAsync(user, Mine, Ct);
        Assert.True(mine.Status == HttpStatusCode.OK, mine.Body);
        return mine.Json;
    }

    private async Task<JsonElement> CardAsync(Guid user, Guid request) =>
        (await _h.GetAsync(user, "/api/iam/maker-checker-requests/pending", Ct)).Json.GetProperty("toDecide").EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == request);

    private static string? Detail(JsonElement card, string label) =>
        card.GetProperty("details").EnumerateArray().Where(d => d.GetProperty("label").GetString() == label).Select(d => d.GetProperty("text").GetString()).FirstOrDefault();

    private Task<long> AccountsAsync(Guid employment) => _h.ScalarAsync<long>("select count(*) from hrm.employee_bank_accounts where employment_id = $1", Ct, employment);

    private static string Title(Answer a) => a.Json.GetProperty("title").GetString()!;

    private static string FieldError(Answer a, string field) => a.Json.GetProperty("errors").GetProperty(field)[0].GetString()!;

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    [Trait("Requirement", "FR-XM-32")]
    public async Task G4_FR_HRM_MOB_62_FR_XM_32_Acceptance_ones_own_request_always_waits_for_HR_even_where_HR_itself_needs_no_second_person()
    {
        var r = await SetUpAsync();
        var iban = NewIban();
        Assert.True((await MineAsync(r.User)).GetProperty("mayAsk").GetBoolean());
        var request = await AskAsync(r.User, Add(iban));
        Assert.Equal(0L, await AccountsAsync(r.Employment));

        // The person's page says what waits, with the last characters only; HR's page says that the employee asked, not what.
        var waiting = await MineAsync(r.User);
        var last = waiting.GetProperty("request");
        Assert.Equal((request, "pending", "my new bank"), (last.GetProperty("id").GetGuid(), last.GetProperty("status").GetString(), last.GetProperty("reason").GetString()));
        Assert.Equal(iban[^4..], last.GetProperty("changes")[0].GetProperty("last4").GetString());
        Assert.DoesNotContain(iban, waiting.ToString(), StringComparison.Ordinal);
        Web.WebAnswers.Same("my-bank-waiting", waiting, "status", "action", "paymentMode", "splitKind");
        var hrList = (await _h.GetAsync(r.Hr, $"/api/hrm/employments/{r.Employment}/bank-accounts", Ct)).Json;
        var pending = Assert.Single(hrList.GetProperty("pending").EnumerateArray());
        Assert.True(pending.GetProperty("byEmployee").GetBoolean());
        Assert.DoesNotContain(iban[^4..], hrList.ToString(), StringComparison.Ordinal);

        // Never the person, not even with every right of HR (FR-XM-32); a stranger does not know it.
        await _h.AssignAsync(r.User, await _h.ScalarAsync<Guid>("select id from iam.roles where code = 'hr_admin'", Ct), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(r.User, request, "approve", "mine")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await DecideAsync(r.User, request, "reject", "mine")).Status);
        var (_, stranger) = await r.Org.HireAsync("employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(stranger, $"{Ask}/{request}/withdraw", new { }, Ct)).Status);
        Assert.Equal(JsonValueKind.Null, (await MineAsync(stranger)).GetProperty("request").ValueKind);

        // HR reads who asks and decides; only then the account is there.
        var card = await CardAsync(r.Hr, request);
        Assert.Equal("hrm.employee_bank_accounts.own_request", card.GetProperty("kind").GetString());
        Assert.True(card.GetProperty("canApprove").GetBoolean(), card.ToString());
        Assert.Equal("****" + iban[^4..], Detail(card, "changes.detail.iban"));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, request, "approve", "called the employee")).Status);
        var after = await MineAsync(r.User);
        Assert.Equal("****" + iban[^4..], Assert.Single(after.GetProperty("items").EnumerateArray()).GetProperty("iban").GetString());
        Assert.Equal("approved", after.GetProperty("request").GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("request").GetProperty("reason").ValueKind); // what HR notes for itself is not shown
        Assert.Equal(r.Hr, await _h.ScalarAsync<Guid>("select created_by from hrm.employee_bank_accounts where employment_id = $1", Ct, r.Employment));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    [Trait("Requirement", "FR-HRM-EMP-06")]
    public async Task G4_FR_HRM_MOB_62_EMP_06_a_person_replaces_and_splits_from_today_on_never_the_days_before_and_never_without_an_account()
    {
        var r = await SetUpAsync();
        var first = NewIban();
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/hrm/employments/{r.Employment}/bank-accounts", new { changes = new[] { Add(first, from: r.Org.Today.AddDays(-30)) }, reason = "hire" }, Ct)).Status);
        var today = DateOnly.Parse((await MineAsync(r.User)).GetProperty("firstDay").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        var row = (await MineAsync(r.User)).GetProperty("items")[0];
        var (id, rowVersion) = (row.GetProperty("id").GetGuid(), row.GetProperty("rowVersion").GetInt64());
        Task<Answer> Try(params object[] changes) => _h.PostAsync(r.User, Ask, new { changes }, Ct);
        string Iso(int days) => ReportOrg.Iso(today.AddDays(days));

        Assert.Equal("errors.hrm.bank_account.own_from_today", FieldError(await Try(Add(NewIban(), "percent", 10m, today.AddDays(-1))), "changes[0].validFrom"));
        Assert.Equal("errors.hrm.bank_account.own_from_today", FieldError(await Try(new { action = "change", id, rowVersion, effectiveFrom = Iso(-1), accountTitle = "A" }), "changes[0].effectiveFrom"));
        Assert.Equal("errors.hrm.bank_account.own_from_today", FieldError(await Try(new { action = "end", id, rowVersion, validTo = Iso(-1) }), "changes[0].validTo"));
        Assert.Equal("errors.hrm.bank_account.own_no_removal", FieldError(await Try(new { action = "remove", id, rowVersion }), "changes[0].action"));
        Assert.Equal("errors.hrm.bank_account.own_none_left", Title(await Try(new { action = "end", id, rowVersion, validTo = Iso(3) })));
        Assert.Equal("errors.hrm.bank_account.iban_invalid", FieldError(await Try(Add("PK00MEZN0000000000000000")), "changes[0].iban")); // HR's checks are the same
        Assert.Equal("errors.hrm.bank_account.two_remainders", Title(await Try(Add(NewIban()))));
        Assert.Equal(HttpStatusCode.NotFound, (await Try(new { action = "end", id = Guid.NewGuid(), rowVersion, validTo = Iso(3) })).Status);

        // A new account for the pay and a quarter left on the old one, in one request; a change without a day starts today and leaves the days before as they were.
        var second = NewIban();
        var request = await AskAsync(r.User, new { action = "change", id, rowVersion, splitKind = "percent", splitValue = 25m }, Add(second));
        Assert.Equal("errors.hrm.bank_account.own_waiting", Title(await Try(Add(NewIban(), "percent", 5m)))); // one at a time
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, request, "approve", "ok")).Status);
        var items = (await MineAsync(r.User)).GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("iban").GetString()![^4..], i => (i.GetProperty("splitKind").GetString(), i.GetProperty("splitValue").ToString()));
        Assert.Equal(2, items.Count);
        Assert.Equal(("percent", "25"), (items[first[^4..]].Item1, items[first[^4..]].Item2.Split('.')[0]));
        Assert.Equal("remainder", items[second[^4..]].Item1);
        Assert.Equal("remainder", await _h.ScalarAsync<string>("select split_kind from hrm.employee_bank_accounts where id = $1 and valid_to = $2", Ct, id, today)); // the old terms stand for the days before

        // One that starts later is told apart from the accounts of today.
        var now = (await MineAsync(r.User)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("splitKind").GetString() == "remainder");
        var later = await AskAsync(r.User, new { action = "end", id = now.GetProperty("id").GetGuid(), rowVersion = now.GetProperty("rowVersion").GetInt64(), validTo = Iso(10) }, Add(NewIban(), from: today.AddDays(10)));
        Assert.Contains((await CardAsync(r.Hr, later)).GetProperty("details").EnumerateArray(), d => d.GetProperty("text").GetString() == "****" + second[^4..]); // the approver reads which account stops
        var hr = await _h.GetAsync(r.Hr, $"/api/hrm/employments/{r.Employment}/bank-accounts", Ct);
        Assert.Equal(3, hr.Json.GetProperty("items").GetArrayLength());
        Web.WebAnswers.Same("bank-accounts", hr.Json, "paymentMode", "splitKind", "byEmployee");
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, later, "approve", "ok")).Status);
        var mine = await MineAsync(r.User);
        Assert.Equal((2, 1), (mine.GetProperty("items").GetArrayLength(), mine.GetProperty("upcoming").GetArrayLength()));
        Web.WebAnswers.Same("my-bank", mine, "status", "action", "paymentMode", "splitKind");
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-EMP-18")]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    public async Task G4_FR_HRM_EMP_18_the_person_is_not_told_that_somebody_else_has_the_account_the_approver_is_and_a_review_case_opens()
    {
        var r = await SetUpAsync();
        var iban = NewIban();
        var (other, _) = await r.Org.HireAsync("employee");
        var asked = await _h.PostAsync(r.User, Ask, new { changes = new[] { Add(iban) } }, Ct);
        var alone = await CardAsync(r.Hr, asked.Json.GetProperty("requestId").GetGuid());
        Assert.Null(Detail(alone, "hrm.bank_account.detail.answer"));

        // Somebody else gets the account while the request waits: the approver sees it at once, the person's answers stay word for word the same.
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.Hr, $"/api/hrm/employments/{other}/bank-accounts", new { changes = new[] { Add(iban) }, reason = "x" }, Ct)).Status);
        var request = asked.Json.GetProperty("requestId").GetGuid();
        var card = await CardAsync(r.Hr, request);
        Assert.Equal("hrm.bank_account.answer.own", Detail(card, "hrm.bank_account.detail.answer"));
        Assert.Contains(card.GetProperty("details").EnumerateArray(), d => d.GetProperty("label").GetString() == "hrm.bank_account.detail.same_account");
        Assert.True(card.GetProperty("canApprove").GetBoolean(), card.ToString());
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"{Ask}/{request}/withdraw", new { }, Ct)).Status);
        var again = await _h.PostAsync(r.User, Ask, new { changes = new[] { Add(iban) } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, again.Status);
        Assert.Equal(asked.Json.EnumerateObject().Select(p => p.Name), again.Json.EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain("same", (await MineAsync(r.User)).ToString(), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, again.Json.GetProperty("requestId").GetGuid(), "approve", "a couple")).Status);
        Assert.Equal("open", await _h.ScalarAsync<string>(
            "select c.status from hrm.person_duplicate_cases c join hrm.employments e on e.person_id = c.person_id where e.id = $1 and c.match_kind = 'bank_account'", Ct, r.Employment));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    [Trait("Requirement", "FR-KRN-IAM-14")]
    public async Task G4_FR_KRN_IAM_14_a_waiting_request_is_taken_back_only_by_who_asked_and_a_decided_one_stays_decided()
    {
        var r = await SetUpAsync(hrNeedsApproval: true);
        var request = await AskAsync(r.User, Add(NewIban()));
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.Hr, $"{Ask}/{request}/withdraw", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(r.User, $"{Ask}/{request}/withdraw", new { }, Ct)).Status);
        Assert.Equal("withdrawn", await _h.ScalarAsync<string>("select status from iam.maker_checker_requests where id = $1", Ct, request));
        Assert.Equal("errors.hrm.bank_account.own_not_waiting", Title(await _h.PostAsync(r.User, $"{Ask}/{request}/withdraw", new { }, Ct)));
        Assert.Equal("errors.maker_checker.not_pending", Title(await DecideAsync(r.Hr, request, "approve", "late")));
        Assert.Equal(0L, await AccountsAsync(r.Employment));

        // Refused: the reason of HR is what the person reads, and nothing changed.
        var second = await AskAsync(r.User, Add(NewIban()));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, second, "reject", "The title is not your name.")).Status);
        var answer = (await MineAsync(r.User)).GetProperty("request");
        Assert.Equal(("rejected", "The title is not your name."), (answer.GetProperty("status").GetString(), answer.GetProperty("reason").GetString()));
        Assert.Equal(0L, await AccountsAsync(r.Employment));

        // Two presses at the same moment make one request.
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => _h.PostAsync(r.User, Ask, new { changes = new[] { Add(NewIban()) } }, Ct)));
        Assert.Equal([HttpStatusCode.Accepted, HttpStatusCode.Conflict], both.Select(b => b.Status).Order());
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    public async Task G4_FR_HRM_MOB_62_a_company_may_close_it_and_only_an_employee_with_the_right_asks()
    {
        var r = await SetUpAsync();
        await SettingAsync(r.Org.Company, "hrm.ssp.bank_account_requests", false);
        Assert.False((await MineAsync(r.User)).GetProperty("mayAsk").GetBoolean());
        Assert.Equal("errors.hrm.bank_account.own_requests_off", Title(await _h.PostAsync(r.User, Ask, new { changes = new[] { Add(NewIban()) } }, Ct)));
        await SettingAsync(r.Org.Company, "hrm.ssp.bank_account_requests", true);

        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(await _h.UserAsync(Ct), Ask, new { changes = new[] { Add(NewIban()) } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(await _h.UserAsync(Ct, null, "employee"), Ask, new { changes = new[] { Add(NewIban()) } }, Ct)).Status); // no employment of their own
        var (other, _) = await r.Org.HireAsync("employee");
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(r.User, Ask, new { employmentId = other, changes = new[] { Add(NewIban()) } }, Ct)).Status);
        Assert.Equal(0L, await _h.ScalarAsync<long>("select count(*) from iam.maker_checker_requests where subject_id in ($1, $2) and action_type like 'hrm.employee_bank_accounts.%'", Ct, other, r.Employment));
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-MOB-62")]
    [Trait("Requirement", "GHR-02")]
    public async Task G4_FR_HRM_MOB_62_GHR_02_HR_and_the_person_are_told_and_no_notice_or_log_holds_the_account()
    {
        var r = await SetUpAsync();
        await using var rig = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await DispatchAsync(rig);
        Task<long> Told(Guid user, string code) => _h.ScalarAsync<long>("select count(*) from ntf.in_app_items where user_id = $1 and event_code = $2", Ct, user, code);

        var iban = NewIban();
        var before = await Told(r.Hr, "hrm.bank_account.own_waiting"); // HR hears of the requests of the other tests too
        var request = await AskAsync(r.User, Add(iban));
        await DispatchAsync(rig);
        Assert.Equal((1L, 0L, 1L), (await Told(r.Hr, "hrm.bank_account.own_waiting") - before, await Told(r.User, "hrm.bank_account.own_waiting"), await Told(r.User, "hrm.bank_account.own_asked")));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, request, "reject", "no")).Status);
        await AskAsync(r.User, Add(iban));
        _h.Clock.Advance(TimeSpan.FromDays(8)); // nobody decides: the daily job ends it and the person hears of it
        Assert.Equal("expired", (await MineAsync(r.User)).GetProperty("request").GetProperty("status").GetString());
        await rig.QueueAsync("kernel.maker_checker_expire", ct: Ct);
        await rig.RunUntilIdleAsync(rig.Worker(), Ct);
        await DispatchAsync(rig);
        var approved = await AskAsync(r.User, Add(iban));
        Assert.Equal(HttpStatusCode.OK, (await DecideAsync(r.Hr, approved, "approve", "ok")).Status);
        await DispatchAsync(rig);
        Assert.Equal((1L, 1L, 1L), (await Told(r.User, "hrm.bank_account.own_refused"), await Told(r.User, "hrm.bank_account.own_expired"), await Told(r.User, "hrm.bank_account.own_approved")));

        await using var owner = await _h.OwnerAsync(null, Ct);
        foreach (var sql in new[]
        {
            "select count(*) from ntf.in_app_items x where to_jsonb(x)::text like '%' || $1 || '%'", "select count(*) from iam.outbox_messages x where payload::text like '%' || $1 || '%'",
            "select count(*) from hrm.outbox_messages x where payload::text like '%' || $1 || '%'", "select count(*) from iam.maker_checker_requests x where payload::text like '%' || $1 || '%'",
            "select count(*) from aud.change_log x where to_jsonb(x)::text like '%' || $1 || '%'",
        })
        {
            Assert.Equal(0L, await AccessHarness.ScalarAsync<long>(owner, sql, Ct, iban));
        }
    }

    private async Task DispatchAsync(JobRig rig)
    {
        var dispatcher = rig.Provider().GetRequiredService<EventDispatcher>();
        for (var pass = 0; pass < 30 && (await dispatcher.DispatchOnceAsync(_h.Code, Ct)).Count > 0; pass++)
        {
        }
    }
}
