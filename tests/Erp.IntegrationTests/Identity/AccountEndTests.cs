using System.Net;
using Erp.IntegrationTests.Jobs;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.Identity;

namespace Erp.IntegrationTests.Identity;

/// <summary>
/// S1.94b (R-3110): the last day of an account ("Access ends on") is kept. The day itself still counts on the customer's date (Asia/Karachi); from the next day the account is refused as a
/// disabled one is, without waiting for the daily job, which then disables it. Time moves with the harness clock. Phones: <c>DeviceTests</c>; who may set the date: <c>SharedAdministrationTests</c>.
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class AccountEndTests(TenancyFixture fx) : IAsyncLifetime
{
    private IdentityHarness h = null!;
    private string _code = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        h = await IdentityHarness.StartAsync(fx, Ct);
        _code = "ae" + Guid.NewGuid().ToString("N")[..6];
        await fx.ProvisionAsync(_code, Ct);
        await h.SetSettingAsync(_code, "iam.session.absolute_minutes", "2880", null, Ct); // these cases go to the end of the day: a session of 12 hours could be over by itself before it (R-3779)
    }

    public async ValueTask DisposeAsync() => await h.App.DisposeAsync();

    /// <summary>Moves the clock to two minutes before midnight in Karachi and gives that day.</summary>
    private DateOnly ToTheEndOfTheDay()
    {
        var local = TimeZoneInfo.ConvertTime(h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi"));
        var left = TimeSpan.FromHours(24) - local.TimeOfDay - TimeSpan.FromMinutes(2);
        h.Clock.Advance(left > TimeSpan.Zero ? left : left + TimeSpan.FromDays(1));
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(h.Clock.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi")).DateTime);
    }

    private async Task LastDayAsync(Guid user, DateOnly? day)
    {
        await using var owner = await h.OwnerAsync(_code, Ct);
        await IdentityHarness.ExecAsync(owner, "update iam.users set access_valid_to = $2 where id = $1", Ct, user, day);
    }

    /// <summary>
    /// The setting <c>org.time_zone</c> also takes a Windows name, which the database does not know (R-3180): every statement that asks for the last day answers with one, and on the right day.
    /// </summary>
    [Fact]
    public async Task S194b_R3180_FR_ADM_USR_03_the_last_day_is_judged_with_a_time_zone_name_the_database_does_not_know()
    {
        await h.SetSettingAsync(_code, "org.time_zone", "\"Pakistan Standard Time\"", null, Ct);
        var (id, name, tokens) = await h.ActiveUserAsync(_code, Ct);
        var (keeper, _, _) = await h.ActiveUserAsync(_code, Ct); // so that somebody stays when the first one has ended
        var admin = h.AdminToken(_code);
        await using var owner = await h.OwnerAsync(_code, Ct);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await Access.AccessHarness.ScalarAsync<DateTime>(owner, "select now() at time zone 'Pakistan Standard Time'", Ct));
        var (role, permission, company) = (Guid.CreateVersion7(), await Access.AccessHarness.ScalarAsync<Guid>(owner, "select id from iam.permissions where code = 'itg.file_exchanges.manage'", Ct),
            await Access.AccessHarness.ScalarAsync<Guid>(owner, "select id from org.companies order by code limit 1", Ct));
        await IdentityHarness.ExecAsync(owner, """
            insert into iam.roles (id, code, name_i18n, source, is_active, created_at, created_by, updated_at, updated_by)
            select $1, 'zone_test', '{"en":"Zone test","ur":"Zone test"}', 'tenant', true, now(), $2, now(), $2
            """, Ct, role, id);
        await IdentityHarness.ExecAsync(owner, "insert into iam.role_permissions (role_id, permission_id) values ($1, $2)", Ct, role, permission);
        await IdentityHarness.ExecAsync(owner, """
            insert into iam.user_roles (id, user_id, role_id, company_id, valid_from, reason, created_at, created_by, updated_at, updated_by)
            select gen_random_uuid(), u, $2, null, current_date - 400, 'zone test', now(), $1, now(), $1 from unnest(array[$1, $3]::uuid[]) u
            """, Ct, id, role, keeper);
        var day = ToTheEndOfTheDay();
        await LastDayAsync(id, day);

        async Task<(bool Shown, bool Page, bool Holder, bool Second, bool Owner)> OpenAsync()
        {
            var list = await h.GetAsync(_code, "/api/iam/user-overview?search=" + name, admin, Ct);
            Assert.True(list.Status == HttpStatusCode.OK, list.Body);
            var page = await h.GetAsync(_code, $"/api/iam/users/{id}/access", admin, Ct);
            Assert.True(page.Status == HttpStatusCode.OK, page.Body);
            var now = h.Clock.UtcNow;
            await using var tx = await owner.BeginTransactionAsync(Ct);
            var work = new Erp.Kernel.Infrastructure.Workflow.WorkflowWork(owner, tx, now, keeper);
            var holders = await Erp.Kernel.Infrastructure.Workflow.ApproverResolution.RoleHoldersAsync(work, role, company, DateOnly.FromDateTime(now.UtcDateTime), Ct);
            Assert.Equal(holders.Contains(id), await Erp.Kernel.Infrastructure.Workflow.ApproverResolution.ActiveUserAsync(work, id, Ct));
            var others = await Erp.Kernel.Infrastructure.Access.SecondPerson.OthersAsync(owner, tx, keeper, ["itg.file_exchanges.manage"], [], now, Ct);
            var problem = await Erp.Kernel.Infrastructure.Itg.FileExchange.FileExchangeStore.OwnerProblemAsync(owner, tx, id, now, Ct);
            var ended = page.Json.GetProperty("accessEnded").GetBoolean();
            return (!list.Json.GetProperty("items")[0].GetProperty("accessEnded").GetBoolean(), !ended, holders.Contains(id), others.Contains(id), problem is null);
        }

        Assert.Equal((true, true, true, true, true), await OpenAsync());
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(_code, "/api/kernel/me", tokens.Text("accessToken"), Ct)).Status);
        h.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal((false, false, false, false, false), await OpenAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.GetAsync(_code, "/api/kernel/me", tokens.Text("accessToken"), Ct)).Status);

        // The page of deliveries per day is the other reader that gave the name to the database.
        var daily = await h.GetAsync(_code, "/api/ntf/deliveries/daily?days=3", admin, Ct);
        Assert.True(daily.Status == HttpStatusCode.OK, daily.Body);
    }

    [Fact]
    public async Task S194b_R3110_FR_ADM_USR_03_after_the_last_day_an_account_is_refused_everywhere_and_the_daily_job_disables_it()
    {
        var (id, name, first) = await h.ActiveUserAsync(_code, Ct);
        var (staysId, stays, other) = await h.ActiveUserAsync(_code, Ct);
        var (mfaId, mfa, tokens) = await h.ActiveUserAsync(_code, Ct);
        var (secret, _) = await h.EnrolAsync(_code, tokens.Text("accessToken")!, Ct);
        async Task<Answer> AskAsync(Answer session) => await h.GetAsync(_code, "/api/kernel/me", session.Text("accessToken"), Ct);
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(first)).Status);
        var day = ToTheEndOfTheDay();
        var midnight = h.Clock.UtcNow.AddMinutes(2);
        var (guest, _, link) = await h.InviteAsync(_code, Ct);
        foreach (var user in new[] { id, mfaId, guest })
        {
            await LastDayAsync(user, day);
        }

        // The last day still counts, but a token never outlives it.
        var signedIn = await h.SignInAsync(_code, name, IdentityHarness.Password, Ct);
        Assert.Equal(HttpStatusCode.OK, signedIn.Status);
        var token = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ReadJsonWebToken(signedIn.Text("accessToken")!);
        Assert.InRange(new DateTimeOffset(token.ValidTo, TimeSpan.Zero), midnight.AddSeconds(-2), midnight);
        var renewed = await h.RefreshAsync(_code, signedIn.Text("refreshToken")!, Ct);
        Assert.Equal(HttpStatusCode.OK, renewed.Status);
        var forever = await h.SignInAsync(_code, stays, IdentityHarness.Password, Ct);
        Assert.True(new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ReadJsonWebToken(forever.Text("accessToken")!).ValidTo > midnight.UtcDateTime);
        var challenge = (await h.SignInAsync(_code, mfa, IdentityHarness.Password, Ct)).Text("challengeToken")!;

        // The next day: every step is refused with the ordinary answer, before any job ran; somebody without a date goes on.
        await using var owner = await h.OwnerAsync(_code, Ct);
        async Task<bool> OpenAsync() => await Access.AccessHarness.ScalarAsync<bool>(owner, "select " + AccountEnd.OpenSql("u", "$2") + " from iam.users u where u.id = $1", Ct, id, await AccountEnd.TodayAsync(owner, null, h.Clock.UtcNow, Ct));
        Assert.True(await OpenAsync());
        h.Clock.Advance(TimeSpan.FromMinutes(3));

        // What runs or is decided for a person asks the same in SQL: the customer's date, in the customer's own time zone when it has set one.
        Assert.False(await OpenAsync());
        var undo = await h.SetSettingAsync(_code, "org.time_zone", "\"UTC\"", null, Ct);
        Assert.True(await OpenAsync());
        await undo();

        // A running session is refused at its next request with the answer of an ended session; a date moved to the past does the same at once, a later one opens the account again.
        var running = await AskAsync(first);
        Assert.Equal((HttpStatusCode.Unauthorized, "errors.iam.session.ended"), (running.Status, running.Text("title")));
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(other)).Status);
        await LastDayAsync(staysId, day.AddDays(-3));
        Assert.Equal(HttpStatusCode.Unauthorized, (await AskAsync(other)).Status);
        await LastDayAsync(staysId, day.AddDays(3));
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(other)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.RefreshAsync(_code, forever.Text("refreshToken")!, Ct)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.RefreshAsync(_code, renewed.Text("refreshToken")!, Ct)).Status);
        var refused = await h.SignInAsync(_code, name, IdentityHarness.Password, Ct);
        var wrong = await h.SignInAsync(_code, name, "Wrong-Horse-7", Ct);
        Assert.Equal((HttpStatusCode.Unauthorized, wrong.Body), (refused.Status, refused.Body));
        Assert.Contains("disabled", await h.OutcomesAsync(_code, name, Ct));
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.PostAsync(_code, "/api/iam/auth/mfa", new { challengeToken = challenge, code = h.Code(secret) }, ct: Ct)).Status);
        Assert.NotEqual(HttpStatusCode.OK, (await h.PostAsync(_code, "/api/iam/auth/activate", new { token = link, newPassword = IdentityHarness.Password }, ct: Ct)).Status);
        await h.PostAsync(_code, "/api/iam/auth/password/forgot", new { login = name }, ct: Ct);
        Assert.Null(await h.EmailedAsync(_code, id, "identity.password_reset", Ct));
        Assert.Equal("active", await h.StatusAsync(_code, id, Ct));

        await using var jobs = await JobRig.ForExistingAsync(fx, _code, h.Clock, Ct);
        await jobs.QueueAsync(AccountEndJob.JobCode, ct: Ct);
        await jobs.RunUntilIdleAsync(jobs.Worker(), Ct);
        Assert.Equal(("disabled", "disabled", "active", "invited"),
            (await h.StatusAsync(_code, id, Ct), await h.StatusAsync(_code, mfaId, Ct), await h.StatusAsync(_code, staysId, Ct), await h.StatusAsync(_code, guest, Ct)));
        Assert.Contains("iam.user_status_changed", await h.EventsAsync(_code, id, Ct));
        Assert.Equal(0L, await h.CountAsync(_code, "select count(*) from iam.sessions where user_id = any($1) and revoked_at is null", Ct, (object)new[] { id, mfaId }));
    }
}
