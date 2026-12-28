#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Texts;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// S1.94 (CR-220, R-2860 to R-2862; FR-KRN-IAM-12) with the real access engine and the shipped roles: what belongs to the whole customer is changed by an administrator of all companies, never by
/// one whose role was given for a single company. That one still looks after the company, and an administrator of all companies notices nothing.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class CustomerWideRightsTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Pending = "/api/iam/maker-checker-requests/pending";

    private AccessHarness _h = null!;
    private Guid _company;
    private Guid _one;
    private Guid _all;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        _company = await _h.CompanyAsync(Ct);
        await _h.CompanyAsync(Ct); // several companies: for a customer with one, see SharedAdministrationTests (R-2981)
        _one = await _h.UserAsync(Ct);
        await _h.AssignAsync(_one, await _h.RoleIdAsync("tenant_admin", Ct), _company, _h.Today.AddDays(-1), null, Ct);
        _all = await _h.UserAsync(Ct, null, "tenant_admin");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Code() => "w" + Guid.NewGuid().ToString("N")[..9];

    /// <summary>Another case takes this right from the shipped role for a while, so it is given by a role of its own.</summary>
    private async Task GiveLabelsAsync()
    {
        await _h.GiveAsync(_one, _company, Ct, "cfg.labels.update");
        await _h.GiveAsync(_all, null, Ct, "cfg.labels.update");
    }

    private static object Names(string en) => new { en, ur = "نام" };

    private Task<Answer> ChangeAsync(Guid user, string what) => what switch
    {
        "wording" => _h.PutAsync(user, "/api/cfg/texts", new { catalogue = "web", key = TextTestFiles.Plain, texts = new { en = "Start" } }, Ct),
        "option list" => _h.PostAsync(user, "/api/cfg/option-lists", new { code = Code(), name = Names("Blood group") }, Ct),
        "label" => _h.PutAsync(user, "/api/cfg/label-overrides", new { key = "menu." + Code(), layer = "tenant", texts = Names("Home") }, Ct),
        "role" => _h.PostAsync(user, "/api/iam/roles", new { code = Code(), name = Names("Reader") }, Ct),
        "group" => _h.PostAsync(user, "/api/iam/user-groups", new { code = Code(), name = Names("Night shift") }, Ct),
        "bank" => _h.PostAsync(user, "/api/ref/banks", new { code = Code().ToUpperInvariant(), nameI18n = Names("Bank"), countryCode = "PK", isActive = true }, Ct),
        "calendar" => _h.PostAsync(user, "/api/ref/calendars", new { code = Code(), nameI18n = Names("Calendar"), source = "tenant", isActive = true }, Ct),
        "unit type" => _h.PostAsync(user, "/api/org/org-unit-types", new { code = Code().ToUpperInvariant(), nameI18n = Names("Team"), level = 9, isActive = true }, Ct),
        "document type" => _h.PostAsync(user, "/api/hrm/document-types", new { code = Code(), labelEn = "Permit" }, Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(what)),
    };

    [Theory]
    [InlineData("wording")]
    [InlineData("option list")]
    [InlineData("label")]
    [InlineData("role")]
    [InlineData("group")]
    [InlineData("bank")]
    [InlineData("calendar")]
    [InlineData("unit type")]
    [InlineData("document type")]
    public async Task S194_FR_KRN_IAM_12_the_whole_customers_set_up_is_changed_by_an_administrator_of_all_companies_only(string what)
    {
        if (what == "document type")
        {
            await _h.AssignAsync(_one, await _h.RoleIdAsync("hr_admin", Ct), _company, _h.Today.AddDays(-1), null, Ct);
            await _h.AssignAsync(_all, await _h.RoleIdAsync("hr_admin", Ct), null, _h.Today.AddDays(-1), null, Ct);
        }

        if (what == "label")
        {
            await GiveLabelsAsync();
        }

        var refused = await ChangeAsync(_one, what);
        Assert.True((HttpStatusCode.Forbidden, "errors.access.all_companies") == (refused.Status, refused.Text("title")), $"{refused.Status} {refused.Body}");
        var done = await ChangeAsync(_all, what);
        Assert.True((int)done.Status is >= 200 and < 300, $"{done.Status} {done.Body}");
    }

    [Fact]
    public async Task S194_FR_KRN_IAM_12_a_label_of_one_company_is_changed_where_the_right_covers_it()
    {
        await GiveLabelsAsync();
        object Label(Guid company) => new { key = "menu." + Code(), layer = "company", companyId = company, texts = Names("Home") };
        Assert.Equal(HttpStatusCode.OK, (await _h.PutAsync(_one, "/api/cfg/label-overrides", Label(_company), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(_one, "/api/cfg/label-overrides", Label(await _h.CompanyAsync(Ct)), Ct)).Status);
    }

    /// <summary>The web shows a button for what the answer holds: rights that open nothing but refused changes are left out, everything else stays, and an administrator of all companies keeps every one.</summary>
    [Fact]
    public async Task S194_FR_KRN_IAM_12_R2861_the_session_offers_no_change_the_server_would_refuse()
    {
        async Task<HashSet<string>> OfferedAsync(Guid user) =>
            [.. (await _h.GetAsync(user, "/api/kernel/me", Ct)).Json.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()!)];
        var (one, all) = (await OfferedAsync(_one), await OfferedAsync(_all));
        var hidden = all.Except(one, StringComparer.Ordinal).ToList();
        Assert.Contains("cfg.option_lists.create", hidden);
        Assert.Contains("cfg.text_overrides.update", hidden);
        Assert.Contains("iam.roles.manage", hidden);
        string[] reads = ["cfg.field_classifications.read", "iam.security_alerts.read", "iam.security_dashboard.read"]; // about the whole customer (S1.98)
        Assert.All([.. reads, "aud.security_events.view", "aud.verify"], p => Assert.Contains(p, hidden));
        Assert.DoesNotContain(hidden.Except(reads, StringComparer.Ordinal), p => p.EndsWith(".read", StringComparison.Ordinal) || p.StartsWith("org.branches.", StringComparison.Ordinal) || p.StartsWith("iam.users.", StringComparison.Ordinal));
        foreach (var kept in new[] { "org.branches.create", "cfg.setting_values.update", "iam.roles.assign", "iam.users.create", "cfg.option_lists.read" })
        {
            Assert.Contains(kept, one);
        }
    }

    /// <summary>A change of a role waits for a second person: it is shown to every approver and decided only by one of all companies.</summary>
    [Fact]
    public async Task S194_FR_KRN_IAM_14_a_waiting_change_of_the_whole_customer_is_decided_by_an_approver_of_all_companies_only()
    {
        var maker = await _h.UserAsync(Ct, null, "tenant_admin");
        var role = await _h.RoleAsync(Ct, ["iam.users.unlock"]); // a sensitive permission: the change waits
        var held = await _h.PutAsync(maker, $"/api/iam/roles/{role}/permissions", new { permissions = new[] { "iam.users.unlock", "iam.users.read" }, reason = "wider" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        JsonElement Item(Answer list) => list.Json.GetProperty("toDecide").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == request);
        Assert.False(Item(await _h.GetAsync(_one, Pending, Ct)).GetProperty("canApprove").GetBoolean());
        foreach (var decision in new[] { "approve", "reject" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(_one, $"/api/iam/maker-checker-requests/{request}/{decision}", new { reason = "try" }, Ct)).Status);
        }

        Assert.True(Item(await _h.GetAsync(_all, Pending, Ct)).GetProperty("canApprove").GetBoolean());
        var approved = await _h.PostAsync(_all, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "ok" }, Ct);
        Assert.True(approved.Status == HttpStatusCode.OK, approved.Body);
    }

    /// <summary>The same for the changes a module holds: here the customer's own wording, in a customer that asks a second person for it.</summary>
    [Fact]
    public async Task S194_FR_KRN_IAM_14_a_held_change_of_the_whole_customer_does_not_exist_for_an_approver_of_one_company()
    {
        var code = await _h.ProvisionAsync("cw", Ct);
        var maker = await _h.UserAsync(Ct, code, "tenant_admin");
        var second = await _h.UserAsync(Ct, code, "tenant_admin");
        var on = await _h.PutAsync(maker, "/api/cfg/settings/cfg.texts.requires_approval", new { layer = "tenant", value = true, reason = "four eyes" }, Ct, code);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{on.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct, code)).Status);
        var other = await _h.PostAsync(maker, "/api/org/companies", new
        {
            code = "SECOND", nameI18n = Names("Second"), legalName = "Second (Private) Limited", countryCode = "PK", baseCurrencyCode = "PKR", defaultLanguage = "en", costCenterModel = "none", status = "active",
        }, Ct, code);
        Assert.True(other.Status == HttpStatusCode.Created, other.Body); // with one company the role for it covers everything (R-2981)
        var one = await _h.UserAsync(Ct, code);
        await using (var owner = await _h.OwnerAsync(code, Ct))
        {
            await AccessHarness.ExecAsync(owner, """
                insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, created_at, created_by, updated_at, updated_by)
                select gen_random_uuid(), $1, r.id, (select id from org.companies order by created_at limit 1), 'test', current_date - 1, now(), $1, now(), $1 from iam.roles r where r.code = 'tenant_admin'
                """, Ct, one);
        }

        var held = await _h.PutAsync(maker, "/api/cfg/texts", new { catalogue = "web", key = TextTestFiles.Plain, texts = new { en = "Start" } }, Ct, code);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        var request = held.Json.GetProperty("requestId").GetGuid();
        var list = await _h.GetAsync(one, Pending, Ct, code);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.DoesNotContain(request.ToString(), list.Body, StringComparison.Ordinal);
        foreach (var decision in new[] { "approve", "reject" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.PostAsync(one, $"/api/iam/maker-checker-requests/{request}/{decision}", new { reason = "try" }, Ct, code)).Status);
        }

        Assert.Contains(request.ToString(), (await _h.GetAsync(second, Pending, Ct, code)).Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{request}/approve", new { reason = "ok" }, Ct, code)).Status);
    }
}
