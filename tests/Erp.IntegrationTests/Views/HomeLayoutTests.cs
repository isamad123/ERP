using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Views;

/// <summary>
/// Slice S1.91 through the real API pipeline and access engine: the home page set-up per role (FR-HRM-SSP-06, -11). Other customers: the tenant-isolation
/// suite; the phone's card order: <c>DeviceTests</c>.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class HomeLayoutTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Setup = "/api/cfg/home-setup";
    private const string Mine = "/api/kernel/home";
    private AccessHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<Guid> RoleAsync() => _h.RoleAsync(Ct, ["iam.self.manage"]);

    private async Task<Guid> HolderAsync(params Guid[] roles)
    {
        var user = await _h.UserAsync(Ct);
        foreach (var role in roles)
        {
            await _h.AssignAsync(user, role, null, _h.Today.AddDays(-1), null, Ct);
        }

        return user;
    }

    private Task<Guid> AdminAsync() => _h.UserAsync(Ct, null, "tenant_admin");

    private static object Body(long? rowVersion = null, string[]? links = null, object? welcome = null, string? language = null) => new
    {
        tiles = new[] { new { id = "unread", shown = true }, new { id = "approvals", shown = false } },
        cards = new[] { new { id = "leave_balance", shown = true }, new { id = "check_in", shown = false } },
        links = links ?? ["approvals", "notifications"],
        welcome = welcome ?? new { en = "Welcome, team", ur = "خوش آمدید" },
        language,
        rowVersion,
    };

    private async Task<JsonElement> SaveAsync(Guid admin, Guid role, object body)
    {
        var saved = await _h.PutAsync(admin, $"{Setup}/{role}", body, Ct);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        return saved.Json.GetProperty("layouts").EnumerateArray().Single(l => l.GetProperty("roleId").GetGuid() == role);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-06")]
    public async Task S191_FR_HRM_SSP_06_an_administrator_sets_up_a_role_and_its_holders_get_it_and_others_nothing()
    {
        var admin = await AdminAsync();
        var role = await RoleAsync();
        var holder = await HolderAsync(role);
        var other = await HolderAsync(await RoleAsync());

        Assert.Equal(JsonValueKind.Null, (await _h.GetAsync(holder, Mine, Ct)).Json.GetProperty("layout").ValueKind); // no set-up: the home as it was

        var saved = await SaveAsync(admin, role, Body());
        Assert.Equal(1, saved.GetProperty("rowVersion").GetInt64());

        var mine = (await _h.GetAsync(holder, Mine, Ct)).Json.GetProperty("layout");
        Assert.Equal(["unread", "approvals"], mine.GetProperty("tiles").EnumerateArray().Select(t => t.GetProperty("id").GetString()));
        Assert.False(mine.GetProperty("tiles")[1].GetProperty("shown").GetBoolean());
        Assert.Equal(["approvals", "notifications"], mine.GetProperty("links").EnumerateArray().Select(l => l.GetString()));
        Assert.Equal("خوش آمدید", mine.GetProperty("welcome").GetProperty("ur").GetString());
        Assert.Equal(JsonValueKind.Null, (await _h.GetAsync(other, Mine, Ct)).Json.GetProperty("layout").ValueKind);

        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(admin, $"{Setup}/{role}", Body(), Ct)).Status); // no row version
        var again = await SaveAsync(admin, role, Body(rowVersion: 1, welcome: new { en = "", ur = "" }));
        Assert.Equal(JsonValueKind.Null, again.GetProperty("welcome").ValueKind);
        Assert.Equal(HttpStatusCode.Conflict, (await _h.DeleteAsync(admin, $"{Setup}/{role}?rowVersion=1", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.DeleteAsync(admin, $"{Setup}/{role}?rowVersion=2", Ct)).Status);
        Assert.Equal(JsonValueKind.Null, (await _h.GetAsync(holder, Mine, Ct)).Json.GetProperty("layout").ValueKind);
        Assert.True(await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'cfg.home_layouts' and actor_user_id = $1", Ct, admin) >= 3);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-11")]
    public async Task S191_FR_HRM_SSP_11_with_several_roles_the_one_first_in_the_administrators_order_decides()
    {
        var admin = await AdminAsync();
        var (first, second) = (await RoleAsync(), await RoleAsync());
        var holder = await HolderAsync(first, second);
        await SaveAsync(admin, first, Body(welcome: new { en = "First", ur = "پہلا" }));
        await SaveAsync(admin, second, Body(welcome: new { en = "Second", ur = "دوسرا" }));

        async Task<string?> WelcomeAsync() => (await _h.GetAsync(holder, Mine, Ct)).Json.GetProperty("layout").GetProperty("welcome").GetProperty("en").GetString();

        Assert.Equal("First", await WelcomeAsync()); // a new set-up joins the end of the order
        var order = new { roles = new[] { new { roleId = second, rowVersion = 1 }, new { roleId = first, rowVersion = 1 } } };
        var ordered = await _h.PutAsync(admin, $"{Setup}/order", order, Ct);
        Assert.True(ordered.Status == HttpStatusCode.OK, ordered.Body);
        Assert.Equal("Second", await WelcomeAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await _h.PutAsync(admin, $"{Setup}/order", order, Ct)).Status); // the versions of before the move

        // A role the person no longer holds counts no more.
        await _h.ExecAsync("update iam.user_roles set valid_to = $3 where user_id = $1 and role_id = $2", Ct, holder, second, _h.Today);
        Assert.Equal("First", await WelcomeAsync());
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-06")]
    public async Task S191_FR_HRM_SSP_06_only_an_administrator_changes_it_and_only_menu_pages_and_whole_texts_are_taken()
    {
        var admin = await AdminAsync();
        var role = await RoleAsync();
        var plain = await HolderAsync(role);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(plain, Setup, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(plain, $"{Setup}/{role}", Body(), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(plain, $"{Setup}/order", new { roles = new[] { new { roleId = role, rowVersion = 1 } } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.DeleteAsync(plain, $"{Setup}/{role}?rowVersion=1", Ct)).Status);

        async Task RefusedAsync(object body, string field)
        {
            var refused = await _h.PutAsync(admin, $"{Setup}/{role}", body, Ct);
            Assert.True(refused.Status == HttpStatusCode.BadRequest, refused.Body);
            Assert.True(refused.Json.GetProperty("errors").TryGetProperty(field, out _), refused.Body);
        }

        await RefusedAsync(Body(links: ["https://example.test"]), "links");
        await RefusedAsync(Body(links: ["no-such-screen"]), "links");
        await RefusedAsync(Body(welcome: new { en = "Only English", ur = "" }), "welcome");
        await RefusedAsync(Body(welcome: new { en = new string('x', 501), ur = "ا" }), "welcome");
        await RefusedAsync(Body(language: "de"), "language");
        await RefusedAsync(new { cards = new[] { new { id = "pending_sync", shown = false } } }, "cards"); // unsent work is always seen
        Assert.Equal(HttpStatusCode.NotFound, (await _h.PutAsync(admin, $"{Setup}/{Guid.NewGuid()}", Body(), Ct)).Status);
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-06")]
    public async Task S191_FR_HRM_SSP_06_a_change_asks_for_the_right_for_all_companies()
    {
        var admin = await AdminAsync();
        var role = await RoleAsync();
        await SaveAsync(admin, role, Body());
        var right = await _h.RoleAsync(Ct, ["iam.self.manage", "cfg.home_layouts.read", "cfg.home_layouts.update"]);
        var one = await _h.UserAsync(Ct);
        await _h.AssignAsync(one, right, await _h.DefaultCompanyAsync(Ct), _h.Today.AddDays(-1), null, Ct);

        var setup = await _h.GetAsync(one, Setup, Ct);
        Assert.Equal(HttpStatusCode.OK, setup.Status);
        Assert.False(setup.Json.GetProperty("mayChange").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(one, $"{Setup}/{role}", Body(rowVersion: 1), Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PutAsync(one, $"{Setup}/order", new { roles = new[] { new { roleId = role, rowVersion = 1 } } }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.DeleteAsync(one, $"{Setup}/{role}?rowVersion=1", Ct)).Status);
        Assert.Equal(1L, await _h.ScalarAsync<long>("select row_version from cfg.home_layouts where role_id = $1", Ct, role));
        Assert.True((await _h.GetAsync(admin, Setup, Ct)).Json.GetProperty("mayChange").GetBoolean());
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-SSP-06")]
    public async Task S191_FR_HRM_SSP_06_the_roles_starting_language_is_taken_at_the_first_sign_in_only()
    {
        var admin = await AdminAsync();
        var role = await RoleAsync();
        await SaveAsync(admin, role, Body(language: "ur"));

        var h = await IdentityHarness.StartAsync(fx, Ct);
        await using var app = h.App;
        var (user, name, token) = await h.InviteAsync(_h.Code, Ct);
        await _h.AssignAsync(user, role, null, _h.Today.AddDays(-1), null, Ct);
        var activated = await h.PostAsync(_h.Code, "/api/iam/auth/activate", new { token, newPassword = IdentityHarness.Password }, ct: Ct);
        Assert.Equal(HttpStatusCode.OK, activated.Status);
        Task<string> LanguageAsync() => _h.ScalarAsync<string>("select btrim(language) from iam.users where id = $1", Ct, user);
        Assert.Equal("ur", await LanguageAsync());
        Assert.Equal(1L, await _h.ScalarAsync<long>("select count(*) from aud.change_log where entity_type = 'iam.users' and entity_id = $1 and changes @> '[{\"field\":\"language\"}]'", Ct, user));

        // The person's record changed back stays: only the first sign-in takes the role's language.
        await _h.ExecAsync("update iam.users set language = 'en' where id = $1", Ct, user);
        Assert.Equal(HttpStatusCode.OK, (await h.SignInAsync(_h.Code, name, IdentityHarness.Password, Ct)).Status);
        Assert.Equal("en", await LanguageAsync());
    }
}
