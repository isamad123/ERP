#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Attendance;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Tenancy;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Erp.IntegrationTests.Location;

/// <summary>
/// Every log line the location tests' host writes, at every level (R-806, slice S1.64a/b: a boundary, its coordinates and a person's position never go to a log).
/// Added to the host of the "geo" customer, which only the location tests use.
/// </summary>
internal sealed partial class LocationLogs : ILoggerProvider
{
    public static readonly LocationLogs Instance = new();

    public ConcurrentQueue<string> Lines { get; } = new();

    public static void AddTo(IServiceCollection services)
    {
        services.AddSingleton<ILoggerProvider>(Instance);
        // After the fixture's Warning level and the configured category rules: every category from Debug up, more than production writes.
        services.PostConfigure<LoggerFilterOptions>(o =>
        {
            o.Rules.Clear();
            o.MinLevel = LogLevel.Debug;
        });
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    /// <summary>How long a request took ("24.8629ms") has as many decimals as a position and matched one by chance (R-2206); only a number followed by ms goes.</summary>
    [GeneratedRegex(@"\b\d+\.\d+ ?ms\b", RegexOptions.CultureInvariant)]
    private static partial Regex Elapsed();

    private sealed class Logger(LocationLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Lines.Enqueue($"{category}: {Elapsed().Replace(formatter(state, exception), "(elapsed)")} {exception}");
    }
}

/// <summary>
/// A company set up for phone punches with location (slice S1.64b): the attendance rig of S1.30b (HR, pay group with periods, attendance policy), an employee under a line
/// manager who is under a second manager, a factory site with a 100 m circle active from today and the employee's primary site, an <c>attendance_location</c> policy of
/// the asked parameters for every permanent employee, location switched on with the asked retention and grid, a published notice the employee acknowledged, and a phone
/// session of the employee (a registered phone and a device-bound session, as S1.61a signs them in). Punches go through the real receipt filter with Idempotency-Key.
/// </summary>
internal sealed class LocationRig
{
    public const string Root = "/api/hrm/attendance";

    /// <summary>The factory's centre (Karachi), the circle's radius 100 m.</summary>
    public static readonly (decimal Lat, decimal Lon) Centre = (24.860700m, 67.001100m);

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private readonly AccessHarness _h;

    private LocationRig(AccessHarness h, ReportOrg org)
    {
        _h = h;
        Org = org;
    }

    public ReportOrg Org { get; }

    public Guid Admin { get; private set; }

    public Guid Employment { get; private set; }

    public Guid User { get; private set; }

    public Guid ManagerEmployment { get; private set; }

    public Guid ManagerUser { get; private set; }

    public Guid BossUser { get; private set; }

    public Guid Site { get; private set; }

    public Guid Device { get; private set; }

    public Guid Session { get; private set; }

    public string PhoneToken { get; private set; } = string.Empty;

    public DateOnly FirstDay { get; private set; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The mode B policy of the spec's acceptance (reason needed, routes by distance: supervisor from 0 m, manager from 250 m, HR from 1,000 m), offline allowed.</summary>
    public static object Policy(string mode = "B", string mock = "flag", bool reason = true, bool offline = true, object[]? types = null) => new
    {
        mode, accuracyThresholdM = 50, defaultRadiusM = 100, toleranceM = 0, allowedEventTypes = new[] { "in", "out" }, offlineAllowed = offline, photoRequired = false,
        reasonMandatory = reason, mockLocation = mock, remoteWork = false,
        exceptionRoutes = mode is "B" or "D"
            ? new object[] { new { fromDistanceM = 0, severity = "low", route = "supervisor" }, new { fromDistanceM = 250, severity = "medium", route = "manager" }, new { fromDistanceM = 1000, severity = "high", route = "hr" } }
            : Array.Empty<object>(),
        exceptionTypes = types ?? Array.Empty<object>(),
    };

    public static async Task<LocationRig> CreateAsync(AccessHarness h, object? policy = null, bool enabled = true, int retentionMonths = 6, int gridDecimals = 3, bool notice = true)
    {
        ArgumentNullException.ThrowIfNull(h);
        ReportOrg.AvoidMidnight(h, eveningMinutes: 150); // the tests let up to two hours pass and mean one company day
        var org = await ReportOrg.CreateAsync(h);
        var rig = new LocationRig(h, org) { FirstDay = org.Today };
        rig.Admin = await h.UserAsync(Ct, null, "tenant_admin");
        var (boss, bossUser) = await org.HireAsync("line_manager");
        var (manager, managerUser) = await org.HireAsync("line_manager", boss);
        var (employment, user) = await org.HireAsync("employee", manager);
        (rig.BossUser, rig.ManagerEmployment, rig.ManagerUser, rig.Employment, rig.User) = (bossUser, manager, managerUser, employment, user);

        // The site: a location of the company, a 100 m circle, active from today, the employee's primary site.
        var location = Guid.CreateVersion7();
        await h.ExecAsync("""
            insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, '{"en":"Factory"}', $4, '{}', 'SD', 'Asia/Karachi', now(), $5, now(), $5)
            """, Ct, location, org.Company, "LOC" + Guid.NewGuid().ToString("N")[..8], org.Place.Branch, BaselineSeed.SystemUserId);
        var site = await h.PostAsync(org.Hr, Root + "/sites", new { companyId = org.Company, locationId = location, kind = "factory" }, Ct);
        Assert.True(site.Status == HttpStatusCode.Created, site.Body);
        rig.Site = site.Json.GetProperty("id").GetGuid();
        var fence = await h.PostAsync(org.Hr, $"{Root}/sites/{rig.Site}/fences", new { shape = "circle", center = new { latitude = Centre.Lat, longitude = Centre.Lon }, radiusM = 100m }, Ct);
        Assert.True(fence.Status == HttpStatusCode.Created, fence.Body);
        var active = await h.PostAsync(org.Hr, $"{Root}/sites/{rig.Site}/activate", new { rowVersion = 1 }, Ct);
        Assert.True(active.Status == HttpStatusCode.OK, active.Body);
        var applies = await h.PostAsync(org.Hr, $"{Root}/sites/{rig.Site}/applicability", new { kind = "primary", employmentId = employment, precedence = 1, validFrom = ReportOrg.Iso(org.Today) }, Ct);
        Assert.True(applies.Status == HttpStatusCode.Created, applies.Body);

        // The location policy for every permanent employee, from a month ago.
        var from = org.Today.AddDays(-30);
        var (policyId, _) = await h.ActivePolicyAsync(org.Hr, org.Company, "attendance_location", policy ?? Policy(), from, Ct);
        var set = await h.ActivateSetAsync(org.Hr, org.Company, "attendance_location", from, Ct, (policyId, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }]));
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);

        // Phones may capture offline for up to 96 hours (the kernel's S1.61 rule; the backdating window stays 72 hours).
        // Written as set-up: through the API a longer time waits for a second administrator once there are two (X2, R-3343).
        await h.ExecAsync("""
            insert into cfg.setting_values (id, setting_key, layer, scope_id, value, created_at, created_by, updated_at, updated_by)
            values (gen_random_uuid(), 'itg.mobile.max_offline_hours', 'tenant', null, '96', now(), $1, now(), $1)
            on conflict (setting_key, layer, scope_id) do update set value = excluded.value
            """, Ct, BaselineSeed.SystemUserId);
        await rig.SettingAsync("hrm.att.location_enabled", enabled);
        await rig.SettingAsync("hrm.att.evidence_retention_months", retentionMonths);
        await rig.SettingAsync("hrm.att.map_grid_decimals", gridDecimals);
        if (notice)
        {
            await rig.PublishNoticeAsync("Why we take your position");
            var ack = await h.PostAsync(user, Root + "/location-notice/acknowledge", new { versionNo = 1, language = "en" }, Ct);
            Assert.True(ack.Status == HttpStatusCode.Created, ack.Body);
        }

        await rig.PhoneAsync();
        return rig;
    }

    public async Task SettingAsync(string key, object value)
    {
        var set = await _h.PutAsync(Admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = Org.Company, value, reason = "location test" }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    public async Task<int> PublishNoticeAsync(string title)
    {
        var draft = await _h.PostAsync(Org.Hr, Root + "/location-notices", new
        {
            companyId = Org.Company,
            texts = new[]
            {
                new { language = "en", title, body = "We take the phone's position only at the moment you punch, to check you are at your work site. HR and your manager see the result." },
                new { language = "ur", title = "ہم آپ کی جگہ کیوں لیتے ہیں", body = "ہم فون کی جگہ صرف حاضری کے لمحے لیتے ہیں۔" },
            },
        }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        var version = draft.Json.GetProperty("versionNo").GetInt32();
        var published = await _h.PostAsync(Org.Hr, Root + "/location-notices/publish", new { companyId = Org.Company, versionNo = version }, Ct);
        Assert.True(published.Status == HttpStatusCode.OK, published.Body);
        return version;
    }

    /// <summary>A registered phone and a device-bound session of the employee, valid for days on the harness clock (S1.61a).</summary>
    private async Task PhoneAsync() => (Device, Session, PhoneToken) = await AnotherPhoneAsync();

    /// <summary>One more registered phone of the employee, with a session of its own.</summary>
    public async Task<(Guid Device, Guid Session, string Token)> AnotherPhoneAsync()
    {
        var (device, session) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var now = _h.Clock.UtcNow;
        await _h.ExecAsync("""
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.4.0', 'Test phone', 'trusted', '{}'::jsonb, $4, $4, $4, $2, $4, $2)
            """, Ct, device, User, "h-" + Guid.NewGuid().ToString("N"), now);
        await _h.ExecAsync("""
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by)
            values ($1, $2, $3, $3, $4, $5, $6, $3, $2)
            """, Ct, session, User, now, now.AddDays(30), "r-" + Guid.NewGuid().ToString("N"), device);
        return (device, session, _h.Fixture.SessionToken(_h.Code, User, session, device));
    }

    /// <summary>The instant <paramref name="hhmm"/> of a company day.</summary>
    public static DateTimeOffset At(DateOnly day, string hhmm) => ReportOrg.At(day, hhmm);

    /// <summary>Moves the harness clock forward to <paramref name="hhmm"/> of the day <paramref name="days"/> after the rig's first day.</summary>
    public void ClockTo(int days, string hhmm)
    {
        var target = At(FirstDay.AddDays(days), hhmm);
        Assert.True(target > _h.Clock.UtcNow, "the clock only moves forward");
        _h.Clock.Advance(target - _h.Clock.UtcNow);
    }

    /// <summary>A point about <paramref name="metres"/> north of the factory's centre.</summary>
    public static (decimal Lat, decimal Lon) North(decimal metres) => (Math.Round(Centre.Lat + (metres / 111_194.93m), 6), Centre.Lon);

    public static string Key() => "loc-" + Guid.NewGuid().ToString("N");

    /// <summary>A phone punch through the mobile command (Idempotency-Key, capture and device times), as the app sends it.</summary>
    public async Task<Answer> PunchAsync(string direction, (decimal Lat, decimal Lon)? at, DateTimeOffset? capturedAt = null, string? reason = null, bool offline = false,
        bool mock = false, string status = "ok", decimal accuracy = 10m, string? key = null, DateTimeOffset? deviceTime = null, string? token = null)
    {
        using var client = TenancyFixture.Client(_h.App, TenancyFixture.HostOf(_h.Code), token ?? PhoneToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, Root + "/mobile-punches")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                companyId = Org.Company, direction, locationStatus = status, latitude = at?.Lat, longitude = at?.Lon, accuracyM = status == "ok" ? accuracy : (decimal?)null,
                mockLocation = mock, offline, reason,
            }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", key ?? Key());
        if (capturedAt is { } c)
        {
            request.Headers.Add("X-Captured-At", c.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        }

        request.Headers.Add("X-Device-Time", (deviceTime ?? _h.Clock.UtcNow).UtcDateTime.ToString("O", CultureInfo.InvariantCulture)); // the phone's clock when it sends
        using var response = await client.SendAsync(request, Ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>The pending task of a review and who holds it.</summary>
    public async Task<(Guid Task, Guid Assignee, string Step)> TaskAsync(Guid instance)
    {
        await using var c = await _h.OwnerAsync(ct: Ct);
        await using var command = new NpgsqlCommand("select id, coalesce(assignee_user_id, '00000000-0000-0000-0000-000000000000'::uuid), step_key from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", c);
        command.Parameters.Add(new NpgsqlParameter { Value = instance });
        await using var r = await command.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct), "a pending task");
        return (r.GetGuid(0), r.GetGuid(1), r.GetString(2));
    }

    /// <summary>The event row and its evidence row as stored, as text (to prove nothing changed them).</summary>
    public Task<string> RowsOfAsync(Guid eventId) => _h.ScalarAsync<string>("""
        select (select row_to_json(e)::text from hrm.attendance_events e where e.id = $1) || '|' || coalesce((select row_to_json(v)::text from hrm.location_evidence v where v.event_id = $1), '')
        """, Ct, eventId);

    public static Guid EventOf(Answer punch) => Guid.Parse(punch.Json.GetProperty("punch").GetProperty("eventId").GetString()!);

    public static JsonElement Punch(Answer punch) => punch.Json.GetProperty("punch");

    public async Task<T> InCustomerScopeAsync<T>(Func<IServiceProvider, Task<T>> action, TenancyFixture fx)
    {
        ArgumentNullException.ThrowIfNull(fx);
        ResolvedTenant tenant;
        await using (var cp = new NpgsqlConnection(fx.Options.ConnectionString))
        {
            await cp.OpenAsync(Ct);
            tenant = (await Kernel.Infrastructure.ControlPlane.Tenancy.TenantDirectory.FindByCodeAsync(cp, _h.Code, Ct))!;
        }

        var dataSource = await _h.App.Services.GetRequiredService<ITenantDataSourceFactory>().GetAsync(tenant, Ct);
        var licence = await _h.App.Services.GetRequiredService<ILicenceResolver>().ResolveAsync(tenant, dataSource, Ct);
        await using var scope = _h.App.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Bind(tenant, TenantAccessMode.Full, dataSource, licence);
        return await action(scope.ServiceProvider);
    }

    /// <summary>Switches the mobile apps add-on on for the harness's customer (once per fixture; the phone endpoints need it, S1.61a).</summary>
    public static Task LicenseAsync(TenancyFixture fx, string code) => fx.SetClaimAsync(code, "addons", new JsonArray("mobile.apps"), Ct);
}
