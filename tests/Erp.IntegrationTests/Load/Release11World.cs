#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Policies;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Location;
using Erp.IntegrationTests.Sync;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Sync;
using Npgsql;
using NpgsqlTypes;

namespace Erp.IntegrationTests.Load;

/// <summary>The sizes of the Release 1.1 scenarios (slice S1.76c), all worked out from the customer's size so a small run exercises every scenario.</summary>
internal sealed record Release11Sizes(int SyncPhones, int TrafficTasks, int TasksAtRest, int Punches, int Uploads, int QueuePhones, int Applications)
{
    /// <summary>Rows of the sync entity a phone holds before the night, and the changes it missed while it was off.</summary>
    public const int OldNotes = 200, NightNotes = 30;

    /// <summary>Queued actions of one phone in the "100 queued events" measure (spec 06a section 31.2, NFR-01).</summary>
    public const int Queue = 100;

    public static Release11Sizes For(LoadOptions o)
    {
        ArgumentNullException.ThrowIfNull(o);
        var clones = o.Clones;
        return new Release11Sizes(
            SyncPhones: Math.Min(1_000, clones),
            TrafficTasks: Math.Min(2_000, clones),
            TasksAtRest: Math.Min(50_000, clones * 5),
            Punches: Math.Min(10_000, clones),
            Uploads: Math.Min(200, Math.Min(1_000, clones)),
            QueuePhones: Math.Min(20, clones),
            Applications: Math.Min(50_000, clones * 5));
    }
}

/// <summary>
/// What Release 1.1 adds to the synthetic customer of <see cref="LoadGenerator"/> (slice S1.76c, Build item 7): the API makes the attendance site, its boundary, the location policy, the
/// published notice, a task type and two task templates; <c>tests/Load/sql/50-phones.sql</c> and <c>60-tasks.sql</c> give every employee a user, a registered phone with a device-bound session and
/// an accepted notice, and add tasks at rest and fresh ones. Keys are functions of the seed, as in S1.52. The push token of each phone is sealed here with the customer's key, as the API seals it.
/// The site, its rule and the notice are moved back ten days by SQL (triggers off): the services start them today, and the scenarios replay what phones captured last night.
/// </summary>
internal sealed class Release11World
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AccessHarness _a;

    private Release11World(AccessHarness a, LoadWorld w, Release11Sizes sizes) => (_a, W, Sizes) = (a, w, sizes);

    public LoadWorld W { get; }

    public Release11Sizes Sizes { get; }

    public Guid HrAdmin { get; private set; }

    public Guid Executive { get; private set; }

    public Guid Site { get; private set; }

    public string DataHash { get; private set; } = string.Empty;

    /// <summary>The fresh task of phone <paramref name="n"/> (1 based): the sync phones hold the first ones, the traffic phones the ones after them.</summary>
    public Guid SyncTask(int n) => Key($"tf:{n}");

    public Guid TrafficTask(int n) => Key($"tf:{Fresh1 + n}");

    public int TrafficPhone(int n) => 1 + ((Fresh1 + n - 1) % W.Options.Clones);

    private int Fresh1 => Sizes.SyncPhones;

    public Guid Employment(int g) => Key($"e:{g}");

    public Guid User(int g) => Key($"u:{g}");

    public LoadPhone Phone(int g) => new(_a, g, User(g), Key($"w:{g}"), Key($"z:{g}"));

#pragma warning disable CA5351 // the generator's deterministic keys (md5 as PostgreSQL makes them), nothing secret
    private Guid Key(string what) => Guid.ParseExact(Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(W.Options.Seed + ":" + what))), "N");
#pragma warning restore CA5351

    /// <summary>The services of the load host beyond the harness's own: the sync test entity (no module offers one in 1.1) and the push provider double.</summary>
    public static void Host(Microsoft.Extensions.DependencyInjection.IServiceCollection services)
    {
        SyncTestSupport.Register(services);
        LoadPushProvider.Register(services);
    }

    public static async Task<Release11World> BuildAsync(AccessHarness a, TenancyFixture fx, LoadWorld w, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(fx);
        ArgumentNullException.ThrowIfNull(w);
        var r = new Release11World(a, w, Release11Sizes.For(w.Options));
        var watch = Stopwatch.StartNew();
        void Step(string name)
        {
            log?.Invoke($"1.1 {name}: {watch.Elapsed.TotalSeconds:0.0} s");
            watch.Restart();
        }

        r.HrAdmin = await a.UserAsync(Ct, null, "hr_admin");
        r.Executive = await a.UserAsync(Ct, null, "executive");
        await a.AssignAsync(w.ManagerUser, await a.RoleIdAsync("line_manager", Ct), null, w.Today.AddDays(-1), null, Ct); // the manager of the 1,000 opens the team pages of 1.1
        await r.LocationAsync();
        Step("site, boundary, policy, notice");
        var (rest, fresh) = await r.TasksAsync();
        var syncRole = await a.RoleAsync(Ct, [SyncTestSupport.Permission], [("*", "all")]);
        Step("task type and templates");

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["seed"] = w.Options.Seed, ["clones"] = Num(w.Options.Clones), ["company"] = w.Company.ToString(), ["today"] = LoadGenerator.Iso(w.Today),
            ["now"] = a.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), ["system"] = BaselineSeed.SystemUserId.ToString(), ["sync_role"] = syncRole.ToString(),
            ["sync_phones"] = Num(r.Sizes.SyncPhones), ["old_notes"] = Num(Release11Sizes.OldNotes), ["tasks"] = Num(r.Sizes.TasksAtRest),
            ["fresh"] = Num(r.Sizes.SyncPhones + r.Sizes.TrafficTasks), ["units"] = "{" + string.Join(",", w.Units) + "}", ["unit_count"] = Num(w.Units.Length),
            ["task_template"] = rest.ToString(), ["fresh_template"] = fresh.ToString(),
        };
        await using var c = await LoadGenerator.AdministratorAsync(fx, a.Code);
        await LoadGenerator.ExecAsync(c, "set session_replication_role = replica");
        await r.BackdateAsync(c);
        foreach (var file in new[] { "50-phones.sql", "60-tasks.sql" })
        {
            await LoadGenerator.ExecAsync(c, LoadGenerator.Fill(await File.ReadAllTextAsync(Path.Combine(LoadGenerator.SqlFolder, file), Ct), values));
            Step("SQL " + file);
        }

        await r.PushTokensAsync(c, fx);
        Step("push tokens sealed");
        await LoadGenerator.ExecAsync(c, "set session_replication_role = origin");
        await LoadGenerator.ExecAsync(c, "analyze");
        await using (var hash = new NpgsqlCommand(await File.ReadAllTextAsync(Path.Combine(LoadGenerator.SqlFolder, "95-hash-1-1.sql"), Ct), c))
        {
            r.DataHash = (string)(await hash.ExecuteScalarAsync(Ct))!;
        }

        Step("analyze and data hash");
        Assert.Equal((long)w.Options.Clones, await a.ScalarAsync<long>("select count(*) from ntf.push_tokens where status = 'active'", Ct));
        Assert.Equal((long)w.Options.Clones, await a.ScalarAsync<long>("select count(*) from hrm.location_acknowledgements", Ct));
        return r;
    }

    /// <summary>The factory of S1.64b's rig for everyone: a 100 m circle, the mode B policy (outside needs a reason and is reviewed), evidence kept, a published notice.</summary>
    private async Task LocationAsync()
    {
        const string root = LocationRig.Root;
        var location = Guid.CreateVersion7();
        await _a.ExecAsync("""
            insert into org.locations (id, company_id, code, name_i18n, branch_id, address, region_code, time_zone, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'LOADSITE', '{"en":"Load factory"}', $3, '{}', 'SD', 'Asia/Karachi', now(), $4, now(), $4)
            """, Ct, location, W.Company, W.Pay.Place.Branch, BaselineSeed.SystemUserId);
        Site = await CreatedAsync(root + "/sites", new { companyId = W.Company, locationId = location, kind = "factory" });
        await CreatedAsync($"{root}/sites/{Site}/fences", new { shape = "circle", center = new { latitude = LocationRig.Centre.Lat, longitude = LocationRig.Centre.Lon }, radiusM = 100m });
        await OkAsync(await _a.PostAsync(W.Hr, $"{root}/sites/{Site}/activate", new { rowVersion = 1 }, Ct));
        var everyone = new { conditions = new[] { new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } } } };
        await CreatedAsync($"{root}/sites/{Site}/applicability", new { kind = "primary", rule = everyone, precedence = 1, validFrom = LoadGenerator.Iso(W.Today) });

        var from = W.Today.AddDays(-30);
        var (policy, _) = await _a.ActivePolicyAsync(W.Hr, W.Company, "attendance_location", LocationRig.Policy(), from, Ct);
        await OkAsync(await _a.ActivateSetAsync(W.Hr, W.Company, "attendance_location", from, Ct, (policy, 1, [new { attribute = "employee_type", @operator = "in", values = new[] { "permanent" } }])));
        await OkAsync(await _a.PutAsync(W.Pay.Admin, "/api/cfg/settings/itg.mobile.max_offline_hours", new { layer = "tenant", value = 96, reason = "load test" }, Ct));
        await W.Pay.SettingAsync("hrm.att.location_enabled", true);
        await W.Pay.SettingAsync("hrm.att.evidence_retention_months", 6);
        await W.Pay.SettingAsync("hrm.att.map_grid_decimals", 3);

        var draft = await _a.PostAsync(W.Hr, root + "/location-notices", new
        {
            companyId = W.Company,
            texts = new[]
            {
                new { language = "en", title = "Why we take your position", body = "Only at the moment you punch, to check you are at your work site." },
                new { language = "ur", title = "ہم آپ کی جگہ کیوں لیتے ہیں", body = "صرف حاضری کے لمحے۔" },
            },
        }, Ct);
        Assert.True(draft.Status == HttpStatusCode.Created, draft.Body);
        await OkAsync(await _a.PostAsync(W.Hr, root + "/location-notices/publish", new { companyId = W.Company, versionNo = draft.Json.GetProperty("versionNo").GetInt32() }, Ct));
    }

    /// <summary>One task worked and approved through the services (the template of the tasks at rest) and one only assigned (the template of the fresh ones).</summary>
    private async Task<(Guid AtRest, Guid Fresh)> TasksAsync()
    {
        const string root = "/api/hrm/tasks";
        var code = "load" + Guid.NewGuid().ToString("N")[..8];
        var type = await _a.PostAsync(W.Hr, "/api/hrm/task-types", new
        {
            companyId = W.Company, code, name = new { en = "Load visit", ur = "دورہ" }, locationPolicy = new { }, evidenceRules = new { }, checkpoints = Array.Empty<object>(), checkpointsOrdered = false,
            completionMode = "each", reviewerRule = "line_manager", fieldDuty = false,
        }, Ct);
        Assert.True(type.Status == HttpStatusCode.Created, type.Body);
        async Task<Guid> AssignedAsync()
        {
            var id = await CreatedAsync(root, new { companyId = W.Company, typeCode = code, title = "Inspect the meter", instructions = "Read the meter.", priority = "high", dueAt = _a.Clock.UtcNow.AddDays(2) });
            await OkAsync(await _a.PostAsync(W.Hr, $"{root}/{id}/assign", new { assignees = new[] { new { kind = "employee", id = W.Templates[0] } } }, Ct));
            return id;
        }

        var rest = await AssignedAsync();
        var worker = await _a.ScalarAsync<Guid>("select user_ref from hrm.employments where id = $1", Ct, W.Templates[0]);
        foreach (var (action, body) in new (string, object)[] { ("acknowledge", new { }), ("start", new { }), ("submit", new { summary = "Done" }) })
        {
            await OkAsync(await _a.PostAsync(worker, $"{root}/{rest}/{action}", body, Ct));
        }

        var review = await _a.ScalarAsync<Guid>("select t.id from wf.workflow_tasks t join hrm.tasks k on k.workflow_instance_id = t.instance_id where k.id = $1 and t.status = 'pending' limit 1", Ct, rest);
        await OkAsync(await _a.PostAsync(W.ManagerUser, $"/api/wf/tasks/{review}/approve", new { comment = "ok" }, Ct));
        return (rest, await AssignedAsync());
    }

    private async Task BackdateAsync(NpgsqlConnection c)
    {
        var then = LoadGenerator.Iso(W.Today.AddDays(-10));
        foreach (var sql in new[]
        {
            $"update hrm.attendance_sites set effective_from = date '{then}' where id = '{Site}'",
            $"update hrm.geo_fences set valid_from = date '{then}' where site_id = '{Site}'",
            $"update hrm.site_applicability set valid_from = date '{then}' where site_id = '{Site}'",
            $"update hrm.location_notices set published_at = published_at - interval '10 days' where company_id = '{W.Company}'",
        })
        {
            await LoadGenerator.ExecAsync(c, sql);
        }
    }

    /// <summary>One active push token per phone, sealed for that phone exactly as <c>PUT /api/ntf/push-tokens</c> seals it.</summary>
    private async Task PushTokensAsync(NpgsqlConnection c, TenancyFixture fx)
    {
        var keys = await TenantFieldKeys.LoadAsync(fx.Secrets, _a.Code, Ct);
        var now = _a.Clock.UtcNow;
        await using var copy = await c.BeginBinaryImportAsync("""
            copy ntf.push_tokens (id, device_id, user_id, provider, token, token_hash, registered_at, failure_count, status, created_at, created_by, updated_at, updated_by, row_version) from stdin (format binary)
            """, Ct);
        for (var g = 1; g <= W.Options.Clones; g++)
        {
            var (device, user) = (Key($"w:{g}"), User(g));
            var token = Encoding.UTF8.GetBytes("load-token-" + device.ToString("N"));
            await copy.StartRowAsync(Ct);
            await copy.WriteAsync(Key($"pt:{g}"), NpgsqlDbType.Uuid, Ct);
            await copy.WriteAsync(device, NpgsqlDbType.Uuid, Ct);
            await copy.WriteAsync(user, NpgsqlDbType.Uuid, Ct);
            await copy.WriteAsync(LoadPushProvider.ProviderCode, NpgsqlDbType.Text, Ct);
            await copy.WriteAsync(keys.Encrypt(token, PushTokenRows.Purpose(device, LoadPushProvider.ProviderCode)), NpgsqlDbType.Bytea, Ct);
            await copy.WriteAsync(Convert.ToHexStringLower(SHA256.HashData(token)), NpgsqlDbType.Text, Ct);
            await copy.WriteAsync(now, NpgsqlDbType.TimestampTz, Ct);
            await copy.WriteAsync(0, NpgsqlDbType.Integer, Ct);
            await copy.WriteAsync("active", NpgsqlDbType.Text, Ct);
            await copy.WriteAsync(now, NpgsqlDbType.TimestampTz, Ct);
            await copy.WriteAsync(user, NpgsqlDbType.Uuid, Ct);
            await copy.WriteAsync(now, NpgsqlDbType.TimestampTz, Ct);
            await copy.WriteAsync(user, NpgsqlDbType.Uuid, Ct);
            await copy.WriteAsync(1L, NpgsqlDbType.Bigint, Ct);
        }

        await copy.CompleteAsync(Ct);
    }

    private async Task<Guid> CreatedAsync(string path, object body)
    {
        var answer = await _a.PostAsync(W.Hr, path, body, Ct);
        Assert.True(answer.Status == HttpStatusCode.Created, path + ": " + answer.Body);
        return answer.Json.TryGetProperty("id", out var id) ? id.GetGuid() : Guid.Empty;
    }

    private static Task OkAsync(Answer answer)
    {
        Assert.True(answer.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, answer.Body);
        return Task.CompletedTask;
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One answer to a phone, with the time it took and the two headers the scenarios read.</summary>
internal sealed record PhoneAnswer(HttpStatusCode Status, string Body, double Ms, string? ETag, bool Replayed)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;
}

/// <summary>One registered phone of the synthetic customer: requests with its device-bound session, as the app's client layer sends them (idempotency key, capture time, the phone's clock).</summary>
internal sealed class LoadPhone(AccessHarness a, int number, Guid user, Guid device, Guid session)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpClient? _client;
    private DateTime _minted;

    public int Number { get; } = number;

    public Guid User { get; } = user;

    public Guid Device { get; } = device;

    /// <summary>The client with a token of this phone's session; a new token after five minutes (they live ten).</summary>
    private HttpClient Client()
    {
        if (_client is null || DateTime.UtcNow - _minted > TimeSpan.FromMinutes(5))
        {
            _client?.Dispose();
            _client = TenancyFixture.Client(a.App, TenancyFixture.HostOf(a.Code), a.Fixture.SessionToken(a.Code, User, session, Device));
            _minted = DateTime.UtcNow;
        }

        return _client;
    }

    public Task<PhoneAnswer> GetAsync(string path, string? etag = null) => SendAsync(HttpMethod.Get, path, etag: etag);

    public Task<PhoneAnswer> CommandAsync(string path, object body, string key, DateTimeOffset? capturedAt = null) =>
        SendAsync(HttpMethod.Post, path, new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json"), key, capturedAt);

    public async Task<PhoneAnswer> SendAsync(HttpMethod method, string path, HttpContent? content = null, string? key = null, DateTimeOffset? capturedAt = null, string? etag = null, string? chunkSha = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = content };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
            request.Headers.Add("X-Device-Time", a.Clock.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        }

        if (capturedAt is { } c)
        {
            request.Headers.Add("X-Captured-At", c.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        }

        if (etag is not null)
        {
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
        }

        if (chunkSha is not null)
        {
            request.Headers.Add("X-Chunk-Sha256", chunkSha);
        }

        var client = Client();
        var watch = Stopwatch.StartNew();
        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return new PhoneAnswer(response.StatusCode, text, watch.Elapsed.TotalMilliseconds, response.Headers.ETag?.ToString(), response.Headers.Contains("Idempotent-Replayed"));
    }

    /// <summary>A phone punch with a position (S1.64b), at the site or outside it with a reason.</summary>
    public Task<PhoneAnswer> PunchAsync(Guid company, string direction, decimal metresNorth, string key, DateTimeOffset? capturedAt = null)
    {
        var (lat, lon) = LocationRig.North(metresNorth);
        return CommandAsync(LocationRig.Root + "/mobile-punches", new
        {
            companyId = company, direction, locationStatus = "ok", latitude = lat, longitude = lon, accuracyM = 10m, mockLocation = false, offline = capturedAt is not null,
            reason = metresNorth > 100m ? "Load test: at the customer's gate" : null,
        }, key, capturedAt);
    }
}

/// <summary>A push provider double that answers "delivered" after the wait of a real provider's round trip (<c>ERP_LOAD_PUSH_MS</c>; an assumption named in the report, not a measurement).</summary>
internal sealed class LoadPushProvider : Erp.Kernel.Contracts.Sync.IPushProvider
{
    public const string ProviderCode = "load_push";

    private static int _sent;

    public static int DelayMs { get; } = int.TryParse(Environment.GetEnvironmentVariable("ERP_LOAD_PUSH_MS"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 50;

    public static int Sent => Volatile.Read(ref _sent);

    public string Code => ProviderCode;

    public static void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Erp.Kernel.Contracts.Sync.IPushProvider, LoadPushProvider>(services);

    public async Task<Erp.Kernel.Contracts.Sync.PushDelivery> SendAsync(Erp.Kernel.Contracts.Sync.PushMessage message, CancellationToken cancellationToken)
    {
        await Task.Delay(DelayMs, cancellationToken);
        Interlocked.Increment(ref _sent);
        return Erp.Kernel.Contracts.Sync.PushDelivery.Delivered;
    }
}
