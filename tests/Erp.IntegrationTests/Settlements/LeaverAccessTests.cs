using System.Net;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Contracts.Api;
using Erp.Hrm.Contracts.Payroll;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Payslips;
using Erp.IntegrationTests.Tenancy;
using Erp.IntegrationTests.Web;
using Erp.Kernel.Api.Identity;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.IntegrationTests.Settlements;

/// <summary>
/// The limited sign-in of a person who left (gap part G24, B100, R-3861 to R-3864; ruled in R-3419; FR-HRM-PAY-27, FR-HRM-ONB-17, FR-HRM-EMP-17, FR-KRN-IAM-10): their own settlement, payslips and tax
/// certificates until the day the company set, and nothing else, whatever roles the account still holds. Every address of the host is asked. Phones: <c>DeviceTests</c>.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed partial class LeaverAccessTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string S = SettlementRig.Settlements;
    private const string Separations = "/api/hrm/separations";
    private const string Closed = "errors.user.leaver_closed";

    /// <summary>
    /// The reviewed list: what a leaver's sign-in reaches. A new line needs the product owner's word; the address must answer only the caller's own things to somebody who holds no more than
    /// <c>LeaverRights</c> and the kernel's own code.
    /// </summary>
    private static readonly string[] Open =
    [
        "GET /api/hrm/me/settlement", "GET /api/hrm/me/settlement/{id:guid}/documents/{letterId:guid}", "GET /api/hrm/my/payslip-password", "GET /api/hrm/my/payslips", "GET /api/hrm/my/tax-certificates",
        "GET /api/hrm/payslips/{id:guid}", "GET /api/hrm/payslips/{id:guid}/file", "GET /api/hrm/tax-certificates/{id:guid}", "GET /api/hrm/tax-certificates/{id:guid}/file",
        "GET /api/kernel/capabilities", "GET /api/kernel/labels", "GET /api/kernel/me", "GET /api/kernel/menu", "GET /api/kernel/texts", // the frame of the page
        "POST /api/hrm/me/settlement/{id:guid}/acknowledge", "POST /api/iam/auth/sign-out", "PUT /api/hrm/my/payslip-password",
    ];

    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateOnly d) => SettlementRig.Iso(d);

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        ReportOrg.AvoidMidnight(_h);
    }

    public ValueTask DisposeAsync()
    {
        _h.Clock.Reset(); // other tests share the harness
        return ValueTask.CompletedTask;
    }

    private sealed record Asker(Guid UserId) : BuildingBlocks.Application.Security.ICurrentActor;

    [GeneratedRegex(@"\{\*{0,2}(?<name>[A-Za-z]+)(?<rule>[:?][^}]*)?\}")]
    private static partial Regex Parameter();

    private static string Filled(string pattern) => Parameter().Replace(pattern, m => m.Groups["rule"].Value switch
    {
        var r when r.Contains("guid", StringComparison.Ordinal) => Guid.NewGuid().ToString(),
        var r when r.Contains("int", StringComparison.Ordinal) || r.Contains("long", StringComparison.Ordinal) => "2026",
        var r when r.Contains("date", StringComparison.Ordinal) => "2026-01-01",
        _ => "x",
    });

    private async Task RunJobAsync(string job)
    {
        await using var jobs = await JobRig.ForExistingAsync(fx, _h.Code, _h.Clock, Ct);
        await jobs.QueueAsync(job, ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
    }

    private static Task DaysAsync(SettlementRig r, int days) => r.SettingAsync("hrm.sep.leaver_access_days", days); // more days are agreed to by a second administrator

    private Task<string> AccountAsync(Guid user) =>
        _h.ScalarAsync<string>("select status || '|' || coalesce(access_limit, '-') || '|' || coalesce(to_char(access_valid_to, 'YYYY-MM-DD'), '-') from iam.users where id = $1", Ct, user);

    [Fact]
    public async Task G24_FR_KRN_IAM_10_FR_HRM_EMP_17_every_address_refuses_a_leaver_but_the_reviewed_ones()
    {
        // A customer of its own with every add-on: an address of a part that is not licensed would answer "not found" before anybody asks who is there.
        var h = await AccessHarness.ForTenantAsync(fx, "lv");
        await fx.SetClaimAsync(h.Code, "addons", new System.Text.Json.Nodes.JsonArray("mobile.apps", "iam.sod"), Ct);
        var leaver = await h.UserAsync(Ct, null, "tenant_admin", "hr_admin", "payroll_manager", "payroll_officer", "auditor", "employee"); // whatever the account still holds
        await h.ExecAsync("update iam.users set access_limit = 'leaver', access_valid_to = $2 where id = $1", Ct, leaver, h.Today.AddDays(30));

        var addresses = ((IEndpointRouteBuilder)h.App).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"]).Select(m => (Method: m, Pattern: "/" + e.RoutePattern.RawText!.TrimStart('/'), Endpoint: e)))
            .DistinctBy(a => (a.Method, a.Pattern)).ToList();
        Assert.Equal(Open, addresses.Where(a => a.Endpoint.Metadata.GetMetadata<OpenToLeaversMetadata>() is not null).Select(a => $"{a.Method} {a.Pattern}").Order(StringComparer.Ordinal));

        // The console's addresses answer on their own host only; everything else that needs a sign-in is asked for real, with this person's token.
        var asked = addresses.Where(a => LeaverAccessGate.NeedsSignIn(a.Endpoint) && a.Endpoint.Metadata.GetMetadata<PlatformEndpointMetadata>() is null).ToList();
        Assert.True(asked.Count > 1_000, $"{asked.Count}");
        var wrong = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Parallel.ForEachAsync(asked, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct }, async (a, ct) =>
        {
            var key = $"{a.Method} {a.Pattern}";
            if (key == "POST /api/iam/auth/sign-out")
            {
                return;
            }

            using var client = TenancyFixture.Client(h.App, TenancyFixture.HostOf(h.Code), h.Token(leaver));
            using var request = new HttpRequestMessage(new HttpMethod(a.Method), new Uri(Filled(a.Pattern), UriKind.Relative));
            if (a.Method is not ("GET" or "HEAD" or "DELETE"))
            {
                var takes = a.Endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IAcceptsMetadata>()?.ContentTypes ?? [];
                request.Content = takes.Contains("multipart/form-data") ? new MultipartFormDataContent { { new StringContent("x"), "file", "x.csv" } } : new StringContent("{}", System.Text.Encoding.UTF8, takes.Contains("application/octet-stream") ? "application/octet-stream" : "application/json");
            }

            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            var closed = response.StatusCode == HttpStatusCode.Forbidden && body.Contains(Closed, StringComparison.Ordinal);
            if (closed == Open.Contains(key, StringComparer.Ordinal))
            {
                wrong.Add($"{key}: {(int)response.StatusCode} {body[..Math.Min(body.Length, 120)]}");
            }
        });
        Assert.True(wrong.IsEmpty, string.Join(Environment.NewLine, wrong.Order(StringComparer.Ordinal)));
    }

    [Fact]
    public async Task G24_FR_HRM_PAY_27_FR_HRM_ONB_17_FR_HRM_EMP_17_a_leaver_reads_their_own_settlement_until_the_day_the_company_set_and_HR_ends_it_at_once()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        await r.SettlementPolicyAsync();
        await r.GratuityPolicyAsync();
        await DaysAsync(r, 90);
        var last = r.LastMonth.AddDays(19);
        var (employment, user) = await r.HireAsync(r.LastMonth.AddYears(-3), 60_000m);
        await _h.AssignAsync(user, await _h.RoleIdAsync("hr_admin", Ct), null, r.Today.AddDays(-1), null, Ct); // left with a role that opens a great deal
        await _h.AssignAsync(user, await _h.RoleIdAsync("payroll_manager", Ct), null, r.Today.AddDays(-1), null, Ct);
        var separation = await r.SeparationAsync(employment, "resignation", r.LastMonth.AddDays(-60), 30, last, completed: false);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, S, Ct)).Status);

        // The day the exit takes effect: limited, not disabled; the daily job leaves it alone afterwards.
        await RunJobAsync("hrm.separation_complete");
        await RunJobAsync("hrm.separation_complete");
        await RunJobAsync("kernel.account_end");
        var until = last.AddDays(90);
        Assert.Equal($"active|leaver|{Iso(until)}", await _h.ScalarAsync<string>("select status || '|' || access_limit || '|' || to_char(access_valid_to, 'YYYY-MM-DD') from iam.users where id = $1", Ct, user));
        Assert.Equal("completed|true|true", await _h.ScalarAsync<string>("select status || '|' || (access_limited_at is not null) || '|' || (user_disabled_at is null) from hrm.separations where id = $1", Ct, separation));
        Assert.Equal((HttpStatusCode.Forbidden, Closed), await RefusedAsync(user, S));

        // Nobody waits for, asks or counts them: the role is still theirs, and they are no holder of it.
        var role = await _h.RoleIdAsync("hr_admin", Ct);
        var stays = await _h.UserAsync(Ct, null, "hr_admin");
        var holders = await r.InCustomerScopeAsync(sp => sp.GetRequiredService<IRoleDirectory>().HoldersAsync(role, r.Company, _h.Clock.UtcNow, null, Ct));
        Assert.Contains(stays, holders);
        Assert.DoesNotContain(user, holders);

        var id = await r.OpenAsync(separation);
        var run = await _h.ScalarAsync<Guid>("select pay_run_id from hrm.final_settlements where id = $1", Ct, id);
        await r.CalculateAsync(id);
        await r.CalculateRunAsync(run);
        Assert.Equal(HttpStatusCode.Accepted, (await _h.PostAsync(r.Maker, $"{S}/{id}/submit", new { }, Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await r.DecideAsync(SettlementEvents.DocumentType, id, r.Approver)).Status);
        var made = await _h.PostAsync(r.Hr, $"{S}/{id}/documents", new { }, Ct);
        Assert.True(made.Status == HttpStatusCode.OK, made.Body);

        // Their own page: the frame offers two screens and the day; the settlement with its two letters as they were issued, and the acknowledgement.
        var me = await _h.GetAsync(user, "/api/kernel/me", Ct);
        Assert.Equal(Iso(until), me.Json.GetProperty("leaverUntil").GetString());
        Assert.Equal(["hrm.employee_letters.acknowledge", "hrm.employee_letters.read", "hrm.pay_results.read", "hrm.settlement.acknowledge"], me.Json.GetProperty("permissions").EnumerateArray().Select(p => p.GetProperty("code").GetString()));
        Assert.Equal(["my-payslips", "leaver-home"], (await _h.GetAsync(user, "/api/kernel/menu", Ct)).Json.GetProperty("screens").EnumerateArray().Select(x => x.GetProperty("id").GetString()));
        var mine = await _h.GetAsync(user, "/api/hrm/me/settlement", Ct);
        var own = Assert.Single(mine.Json.GetProperty("items").EnumerateArray());
        WebAnswers.Same("leaver-settlement", mine.Json, "status", "letterType");
        var letters = own.GetProperty("documents").EnumerateArray().Select(d => d.GetProperty("letterId").GetGuid()).ToArray();
        Assert.Equal(2, letters.Length);
        var (_, colleague) = await r.HireAsync(r.LastMonth.AddYears(-1), 30_000m);
        foreach (var letter in letters)
        {
            Assert.StartsWith("%PDF", await FileAsync(user, $"/api/hrm/me/settlement/{id}/documents/{letter}"), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(colleague, $"/api/hrm/me/settlement/{id}/documents/{letter}", Ct)).Status);
            Assert.Equal((HttpStatusCode.Forbidden, Closed), await RefusedAsync(user, $"/api/hrm/letters/{letter}"));
        }

        Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(user, $"/api/hrm/me/settlement/{id}/documents/{Guid.NewGuid()}", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, "/api/hrm/my/payslips", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, "/api/hrm/my/payslip-password", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, "/api/hrm/my/tax-certificates", Ct)).Status);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(user, $"/api/hrm/me/settlement/{id}/acknowledge", new { }, Ct)).Status);

        // The last day can be moved, never cleared, neither through the address of users nor by any login of the database (R-3861).
        var admin = await _h.UserAsync(Ct, null, "tenant_admin");
        async Task<Answer> UntilAsync(DateOnly? day)
        {
            var now = (await _h.GetAsync(admin, $"/api/iam/users/{user}", Ct)).Json;
            string? Of(string name) => now.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            return await _h.PutAsync(admin, $"/api/iam/users/{user}", new
            {
                username = Of("username"), email = Of("email"), displayName = Of("displayName"), defaultCompanyId = Of("defaultCompanyId"), language = Of("language"), timeZone = Of("timeZone"),
                employeeRef = Of("employeeRef"), accessValidTo = day, rowVersion = now.GetProperty("rowVersion").GetInt64(),
            }, Ct);
        }

        var cleared = await UntilAsync(null);
        Assert.Equal((HttpStatusCode.BadRequest, "errors.user.leaver_needs_last_day"), (cleared.Status, cleared.Text("title")));
        Assert.Equal("ck_users_limited_last_day", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _h.ExecAsync("update iam.users set access_valid_to = null where id = $1", Ct, user))).ConstraintName);
        Assert.Equal(HttpStatusCode.OK, (await UntilAsync(until.AddDays(-1))).Status);
        Assert.Equal(HttpStatusCode.OK, (await UntilAsync(until)).Status);
        Assert.Equal($"active|leaver|{Iso(until)}", await AccountAsync(user));

        // HR sees the day and ends it at once; somebody who may only read exits does not. The next request is refused, whatever token it carries.
        var page = await _h.GetAsync(r.Hr, $"{Separations}/{separation}", Ct);
        Assert.Equal((Iso(until), true, true), (page.Json.GetProperty("leaverSignIn").GetProperty("until").GetString(), page.Json.GetProperty("leaverSignIn").GetProperty("open").GetBoolean(), page.Json.GetProperty("leaverSignIn").GetProperty("mayEnd").GetBoolean()));
        WebAnswers.Same("leaver-sign-in", page.Json, "kind", "status");
        var reader = await _h.UserAsync(Ct);
        await _h.AssignAsync(reader, await _h.RoleAsync(Ct, ["hrm.separations.read"], [("*", "all")]), null, r.Today.AddDays(-1), null, Ct);
        Assert.False((await _h.GetAsync(reader, $"{Separations}/{separation}", Ct)).Json.GetProperty("leaverSignIn").GetProperty("mayEnd").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(reader, $"{Separations}/{separation}/end-sign-in", new { }, Ct)).Status);
        var ended = await _h.PostAsync(r.Hr, $"{Separations}/{separation}/end-sign-in", new { }, Ct);
        Assert.True(ended.Status == HttpStatusCode.OK, ended.Body);
        Assert.Equal((HttpStatusCode.Unauthorized, "errors.iam.session.ended"), await RefusedAsync(user, "/api/hrm/me/settlement"));
        Assert.Equal((HttpStatusCode.Unauthorized, "errors.iam.session.ended"), await RefusedAsync(user, S));
        Assert.Equal("disabled", await _h.ScalarAsync<string>("select status from iam.users where id = $1", Ct, user));
        Assert.False((await _h.GetAsync(r.Hr, $"{Separations}/{separation}", Ct)).Json.GetProperty("leaverSignIn").GetProperty("open").GetBoolean());
        Assert.Equal((HttpStatusCode.Conflict, "errors.hrm.separations.sign_in_not_open"), await PostedAsync(r.Hr, $"{Separations}/{separation}/end-sign-in"));

        // An administrator who switches the account on again gives the whole of it back; then the last day may go.
        var on = await _h.PostAsync(admin, $"/api/iam/users/{user}/status", new { status = "active", reason = "TEST came back" }, Ct);
        Assert.True(on.Status is HttpStatusCode.OK or HttpStatusCode.NoContent, on.Body);
        Assert.Equal(HttpStatusCode.OK, (await UntilAsync(null)).Status);
        Assert.Equal("active|-|-", await AccountAsync(user));
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, S, Ct)).Status);
    }

    [Fact]
    public async Task G24_R3912_FR_HRM_EMP_13_FR_HRM_EMP_17_somebody_who_leaves_two_jobs_keeps_the_sign_in_until_the_latest_day_any_of_the_exits_gives()
    {
        var (gives, givesNone) = (await SettlementRig.CreateAsync(_h, fx), await SettlementRig.CreateAsync(_h, fx));
        await DaysAsync(gives, 60);
        var (start, yesterday, submitted) = (gives.LastMonth.AddYears(-1), gives.Today.AddDays(-1), gives.LastMonth.AddDays(-90));
        async Task<(Guid First, Guid Second, Guid User)> TwoJobsAsync(SettlementRig one, SettlementRig two)
        {
            var (first, user) = await one.HireAsync(start, 30_000m);
            var (second, _) = await two.HireAsync(start, 30_000m);
            await _h.ExecAsync("update hrm.employments set user_ref = $1 where id = $2", Ct, user, second);
            return (first, second, user);
        }

        Task<string> ExitsAsync(params Guid[] ids) => _h.ScalarAsync<string>(
            "select string_agg((access_limited_at is not null)::text || '/' || (user_disabled_at is not null)::text, ',' order by id) from hrm.separations where id = any($1)", Ct, (object)ids);

        // The job without days ends first: the account stays whole beside the other one. The exit of the second gives 60 days, and the older exit no longer takes them away in the same night or a later one.
        var (a, b, user) = await TwoJobsAsync(givesNone, gives);
        var first = await givesNone.SeparationAsync(a, "resignation", submitted, 30, yesterday.AddDays(-5), completed: false);
        await RunJobAsync("hrm.separation_complete");
        Assert.Equal("active|-|-", await AccountAsync(user));
        var second = await gives.SeparationAsync(b, "resignation", submitted, 30, yesterday, completed: false);

        // The company that gives no days is the last one left; and an older exit of the same company whose days are over.
        var (c, d, other) = await TwoJobsAsync(gives, givesNone);
        var third = await gives.SeparationAsync(c, "resignation", submitted, 30, yesterday.AddDays(-3), completed: false);
        var fourth = await givesNone.SeparationAsync(d, "resignation", submitted, 30, yesterday, completed: false);
        var (e, f, again) = await TwoJobsAsync(gives, givesNone);
        await _h.ExecAsync("update hrm.employments set status = 'separated', separation_date = $2 where id = $1", Ct, e, yesterday.AddDays(-61));
        var fifth = await gives.SeparationAsync(e, "resignation", submitted, 30, yesterday.AddDays(-61), completed: false);
        var sixth = await givesNone.SeparationAsync(f, "resignation", submitted, 30, yesterday, completed: false);
        for (var night = 0; night < 2; night++)
        {
            await RunJobAsync("hrm.separation_complete");
            Assert.Equal($"active|leaver|{Iso(yesterday.AddDays(60))}", await AccountAsync(user));
            Assert.Equal("true/false,true/false", await ExitsAsync(first, second));
            Assert.Equal($"active|leaver|{Iso(yesterday.AddDays(57))}", await AccountAsync(other));
            Assert.Equal("true/false,true/false", await ExitsAsync(third, fourth));
            Assert.Equal("disabled|-|-", await AccountAsync(again)); // no exit gives a day that is still to come
            Assert.Equal("false/true,false/true", await ExitsAsync(fifth, sixth));
        }
    }

    [Fact]
    public async Task G24_R1251_FR_KRN_CFG_01_FR_ADM_USR_03_more_days_wait_for_a_second_administrator_fewer_do_not_and_the_last_administrator_is_never_limited()
    {
        const string setting = "/api/cfg/settings/hrm.sep.leaver_access_days";
        var h = await AccessHarness.ForTenantAsync(fx, "la");
        var company = await h.DefaultCompanyAsync(Ct);
        var (one, two) = (await h.UserAsync(Ct, null, "tenant_admin"), await h.UserAsync(Ct, null, "tenant_admin"));
        await h.ExecAsync("update iam.users set status = 'disabled' where id <> all($1) and not is_system", Ct, (object)new[] { one, two });
        Task<Answer> SetAsync(int days, bool ofCompany) => h.PutAsync(one, setting, new { layer = ofCompany ? "company" : "tenant", scopeId = ofCompany ? company : (Guid?)null, value = days, reason = "TEST" }, Ct);
        Task<Answer> ResetAsync(bool ofCompany) => h.PostAsync(one, setting + "/reset", new { layer = ofCompany ? "company" : "tenant", scopeId = ofCompany ? company : (Guid?)null, reason = "TEST" }, Ct);
        async Task AgreedAsync(Answer held)
        {
            Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
            Assert.Equal(HttpStatusCode.OK, (await h.PostAsync(two, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
        }

        await AgreedAsync(await SetAsync(30, ofCompany: false));
        Assert.Equal(HttpStatusCode.OK, (await SetAsync(10, ofCompany: true)).Status); // fewer than the 30 that apply there
        await AgreedAsync(await SetAsync(11, ofCompany: true));
        await AgreedAsync(await ResetAsync(ofCompany: true)); // back to the 30 of all companies is more
        await AgreedAsync(await SetAsync(40, ofCompany: true));
        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(ofCompany: true)).Status); // and back from 40 is less
        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(ofCompany: false)).Status);
        Assert.Equal(0L, await h.ScalarAsync<long>("select count(*) from cfg.setting_values where setting_key = 'hrm.sep.leaver_access_days'", Ct));

        // An administrator who left is no administrator any more: the one who stays is neither limited nor switched off.
        ResolvedTenant tenant;
        await using (var cp = new Npgsql.NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, h.Code, Ct))!;
        }

        await using var scope = h.App.Services.CreateAsyncScope();
        var source = await h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, source, await h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, source, Ct));
        var leavers = new Kernel.Infrastructure.Identity.LeaverAccess(scope.ServiceProvider.GetRequiredService<ITenantConnectionProvider>(), h.Clock, new Asker(BaselineSeed.SystemUserId)); // as the daily job does it
        Task<LeaverAccessOutcome> LimitAsync(Guid user) => leavers.LimitAsync(user, h.Today.AddDays(20), "TEST", Ct);
        Assert.Equal(LeaverAccessOutcome.Limited, await LimitAsync(two));
        Assert.Equal(LeaverAccessOutcome.NotAllowed, await LimitAsync(one));
        await h.ExecAsync("update iam.users set access_valid_to = $2 where id = $1", Ct, one, h.Today.AddDays(40)); // nor one who has a last day, when the only other one left
        Assert.Equal(LeaverAccessOutcome.NotAllowed, await LimitAsync(one));
        await h.ExecAsync("update iam.users set access_valid_to = null where id = $1", Ct, one);
        Assert.Equal("active|-", await h.ScalarAsync<string>("select status || '|' || coalesce(access_limit, '-') from iam.users where id = $1", Ct, one));
        var off = await h.PostAsync(one, $"/api/iam/users/{one}/status", new { status = "disabled", reason = "TEST" }, Ct);
        Assert.Equal((HttpStatusCode.BadRequest, "errors.tenant_admin.last_admin"), (off.Status, off.Text("title")));

        // Whatever roles the account still holds, its rights are those named for leavers, over the person's own records only.
        await h.AssignAsync(two, await h.RoleIdAsync("payroll_manager", Ct), null, h.Today.AddDays(-1), null, Ct);
        await using var owner = await h.OwnerAsync(null, Ct);
        var named = h.App.Services.GetServices<Kernel.Contracts.Access.LeaverPermissions>().SelectMany(p => p.Codes).ToHashSet(StringComparer.Ordinal);
        var snapshot = await Kernel.Infrastructure.Access.AccessSnapshot.LoadAsync(owner, null, two, h.Today, Ct, named);
        Assert.Contains(snapshot.Roles.Values, r => r.Permissions.Count > 0);
        Assert.All(snapshot.Roles.Values, r =>
        {
            Assert.Subset(named, r.Permissions);
            Assert.Equal(Kernel.Infrastructure.Access.ScopeRule.Own, r.ScopeFor("hrm.pay_results")!.Kind);
            Assert.Equal(Kernel.Infrastructure.Access.ScopeRule.Own, Assert.Single(r.Scopes).Value.Kind);
        });
    }

    [Fact]
    public async Task G24_FR_HRM_EMP_17_the_sign_in_ends_after_the_last_of_the_days_and_nobody_gets_one_unless_the_company_sets_them()
    {
        var r = await SettlementRig.CreateAsync(_h, fx);
        var (plain, plainUser) = await r.HireAsync(r.LastMonth.AddYears(-1), 30_000m);
        await r.SeparationAsync(plain, "resignation", r.LastMonth.AddDays(-60), 30, r.LastMonth.AddDays(19), completed: false);
        await RunJobAsync("hrm.separation_complete");
        Assert.Equal("disabled|-", await _h.ScalarAsync<string>("select status || '|' || coalesce(access_limit, '-') from iam.users where id = $1", Ct, plainUser));

        // The days are over already when the exit is recorded late: disabled at once.
        await DaysAsync(r, 2);
        var (late, lateUser) = await r.HireAsync(r.LastMonth.AddYears(-1), 30_000m);
        await r.SeparationAsync(late, "resignation", r.LastMonth.AddDays(-60), 30, r.LastMonth.AddDays(19), completed: false);
        await RunJobAsync("hrm.separation_complete");
        Assert.Equal("disabled|-", await _h.ScalarAsync<string>("select status || '|' || coalesce(access_limit, '-') from iam.users where id = $1", Ct, lateUser));

        // Somebody with another current employment keeps the account whole; the last administrator is never limited.
        var (left, user) = await r.HireAsync(r.LastMonth.AddYears(-1), 30_000m);
        var yesterday = r.Today.AddDays(-1);
        await r.SeparationAsync(left, "resignation", r.LastMonth.AddDays(-60), 30, yesterday, completed: false);
        await RunJobAsync("hrm.separation_complete");
        Assert.Equal($"active|leaver|{Iso(yesterday.AddDays(2))}", await _h.ScalarAsync<string>("select status || '|' || access_limit || '|' || to_char(access_valid_to, 'YYYY-MM-DD') from iam.users where id = $1", Ct, user));
        _h.Clock.Advance(TimeSpan.FromDays(1)); // the second and last of the days still counts
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(user, "/api/hrm/my/payslips", Ct)).Status);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal((HttpStatusCode.Unauthorized, "errors.iam.session.ended"), await RefusedAsync(user, "/api/hrm/my/payslips"));
        await RunJobAsync("kernel.account_end");
        Assert.Equal("disabled", await _h.ScalarAsync<string>("select status from iam.users where id = $1", Ct, user));
    }

    [Fact]
    public async Task G24_FR_HRM_DOC_08_FR_HRM_SSP_01_a_leaver_opens_their_own_payslip_and_nobody_elses_whatever_roles_are_left()
    {
        var p = await PayslipRig.CreateAsync(_h, fx);
        Assert.Equal(HttpStatusCode.Accepted, (await p.GenerateAsync()).Status);
        await p.JobsAsync();
        var (own, others) = (await p.SlipAsync(p.A), await p.SlipAsync(p.B));
        await _h.AssignAsync(p.UserA, await _h.RoleIdAsync("payroll_manager", Ct), null, _h.Today.AddDays(-1), null, Ct);
        await _h.AssignAsync(p.UserA, await _h.RoleAsync(Ct, PayslipRig.OfficerRights, [("*", "all")], [("*", "class:salary", "editable")]), null, _h.Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(p.UserA, $"/api/hrm/payslips/{others}", Ct)).Status);
        await using (var c = await _h.OwnerAsync(null, Ct))
        {
            await AccessHarness.ExecAsync(c, "update iam.users set access_limit = 'leaver', access_valid_to = $2 where id = $1", Ct, p.UserA, _h.Today.AddDays(30));
        }

        var list = await _h.GetAsync(p.UserA, "/api/hrm/my/payslips", Ct);
        Assert.Equal([own], list.Json.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()));
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString((await p.BytesAsync(p.UserA, own))[..8]), StringComparison.Ordinal);
        foreach (var path in new[] { $"/api/hrm/payslips/{others}", $"/api/hrm/payslips/{others}/file" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _h.GetAsync(p.UserA, path, Ct)).Status);
        }

        // The notice that a payslip is ready still reaches them; any other notice does not.
        Assert.Equal(["hrm.payslip.available"], _h.App.Services.GetRequiredService<Kernel.Infrastructure.Notifications.NotificationCatalog>().All.Where(e => e.Leavers).Select(e => e.Code));
    }

    private async Task<(HttpStatusCode Status, string? Title)> RefusedAsync(Guid user, string path)
    {
        var answer = await _h.GetAsync(user, path, Ct);
        return (answer.Status, answer.Text("title"));
    }

    private async Task<(HttpStatusCode Status, string? Title)> PostedAsync(Guid user, string path)
    {
        var answer = await _h.PostAsync(user, path, new { }, Ct);
        return (answer.Status, answer.Text("title"));
    }

    private async Task<string> FileAsync(Guid user, string path)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), _h.Token(user));
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return System.Text.Encoding.ASCII.GetString((await response.Content.ReadAsByteArrayAsync(Ct))[..4]);
    }
}
