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
        async Task<bool> OpenAsync() => await Access.AccessHarness.ScalarAsync<bool>(owner, "select " + AccountEnd.OpenSql("u", "$2") + " from iam.users u where u.id = $1", Ct, id, h.Clock.UtcNow);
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
