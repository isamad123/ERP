using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Infrastructure;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.IntegrationTests.Access;

/// <summary>
/// The access-control tests (slice S1.06) run the real API pipeline with the REAL access engine (no allow-all doubles)
/// against customers provisioned for them alone, so changing baseline roles or the tenant admins never disturbs the
/// S1.03 and S1.05 tests that share the same PostgreSQL fixture.
/// </summary>
public sealed class AccessHarness
{
    private static readonly ConcurrentDictionary<TenancyFixture, Lazy<Task<AccessHarness>>> Instances = new();

    private readonly TenancyFixture _fx;
    private int _counter = 100_000;

    private AccessHarness(TenancyFixture fx, WebApplication app, TestClock clock, string code)
    {
        _fx = fx;
        App = app;
        Clock = clock;
        Code = code;
    }

    public WebApplication App { get; }

    public TestClock Clock { get; }

    /// <summary>The folder of the file store of this customer's host (S1.30b: proof files and exports are written there; a worker over the customer uses the same folder).</summary>
    public string FilesRoot { get; private init; } = string.Empty;

    /// <summary>The customer these tests own.</summary>
    public string Code { get; }

    public TenancyFixture Fixture => _fx;

    public static Task<AccessHarness> ForAsync(TenancyFixture fx) =>
        Instances.GetOrAdd(fx, f => new Lazy<Task<AccessHarness>>(() => StartAsync(f, "s"))).Value;

    /// <summary>The same helpers over the customer and host of another rig (S1.74d review part d4 R1: people and requests in the customer whose data are copied).</summary>
    public static AccessHarness Over(TenancyFixture fx, Documents.DocumentRig rig)
    {
        ArgumentNullException.ThrowIfNull(rig);
        return new AccessHarness(fx, rig.App, rig.Clock, rig.Code);
    }

    private static readonly ConcurrentDictionary<TenancyFixture, Lazy<Task<AccessHarness>>> LoadInstances = new();

    /// <summary>
    /// A customer of its own for tests that write thousands of rows (S1.30b's 10,000 employees): the rows never touch the customer the other access tests share.
    /// </summary>
    public static Task<AccessHarness> ForLoadAsync(TenancyFixture fx) =>
        LoadInstances.GetOrAdd(fx, f => new Lazy<Task<AccessHarness>>(() => StartAsync(f, "pf"))).Value;

    private static readonly ConcurrentDictionary<(TenancyFixture, string), Lazy<Task<AccessHarness>>> TenantInstances = new();

    /// <summary>
    /// A customer of its own under a chosen prefix, with its own host (S1.52: the load test's tenant A and its neighbour B; each prefix is started once per fixture).
    /// </summary>
    /// <param name="fx">The fixture.</param>
    /// <param name="prefix">The customer code's prefix (the fixture's suffix follows).</param>
    /// <param name="hostSettings">Host settings for this harness's host only (the load test runs its hosts with the production refresh interval of settings).</param>
    /// <param name="services">Further services of this harness's host only, added by the first caller of the prefix (S1.64b: the location tests' log capture).</param>
    public static Task<AccessHarness> ForTenantAsync(TenancyFixture fx, string prefix, IReadOnlyDictionary<string, string?>? hostSettings = null,
        Action<IServiceCollection>? services = null) =>
        TenantInstances.GetOrAdd((fx, prefix), k => new Lazy<Task<AccessHarness>>(() => StartAsync(k.Item1, k.Item2, hostSettings, services))).Value;

    private static async Task<AccessHarness> StartAsync(TenancyFixture fx, string prefix, IReadOnlyDictionary<string, string?>? hostSettings = null,
        Action<IServiceCollection>? extra = null)
    {
        var shift = TimeSpan.FromDays(int.TryParse(Environment.GetEnvironmentVariable("ERP_TEST_CLOCK_SHIFT_DAYS"), out var days) ? days : 0);
        var clock = new TestClock { Shift = shift };
        clock.Reset();
        var code = prefix + fx.Suffix;
        var filesRoot = Path.Combine(Path.GetTempPath(), "erp-access-" + Guid.NewGuid().ToString("N"));
        await fx.ProvisionAsync(code, CancellationToken.None);
        var app = await fx.StartAppAsync(null, CancellationToken.None, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(clock);
            // S1.27c: the test server has no client address; a request names one in X-Test-Remote-Address (the key's allow list reads it).
            services.AddTransient<IStartupFilter, TestRemoteAddressFilter>();
            // S1.30b (R-161): the proof files of requests are uploaded through the real attachment API: a folder of its own for the files and a scanner that says clean.
            services.RemoveAll<Erp.Kernel.Infrastructure.Documents.IFileStore>();
            services.AddSingleton<Erp.Kernel.Infrastructure.Documents.IFileStore>(new Erp.Kernel.Infrastructure.Documents.LocalFolderFileStore(filesRoot));
            services.RemoveAll<Erp.Kernel.Infrastructure.Documents.IVirusScanner>();
            services.AddSingleton<Erp.Kernel.Infrastructure.Documents.IVirusScanner>(new Documents.FakeScanner());
            // S1.23a (Build item 1): the policy framework's test types, registered as a module would (tests only).
            services.AddSingleton(new Erp.Hrm.Contracts.Policies.PolicyTypeSource(Policies.PolicyTestSupport.TestTypes));
            // S1.24b (Build item 8): a test merge field of the salary class, registered as payroll will register its own.
            services.AddScoped<Erp.Hrm.Application.Letters.ILetterFieldSource, Letters.TestLetterSalarySource>();
            // S1.22b: the chart's PDF export prints with Chromium, which needs --no-sandbox when the runner is root (as the template tests do).
            services.RemoveAll<Erp.Kernel.Infrastructure.Documents.Templates.PdfRendererOptions>();
            services.AddSingleton(new Erp.Kernel.Infrastructure.Documents.Templates.PdfRendererOptions(null, NoSandbox: true, TimeoutSeconds: 90, Parallel: 2));
            extra?.Invoke(services);
        }, realAccess: true, settings: hostSettings);
        return new AccessHarness(fx, app, clock, code) { FilesRoot = filesRoot };
    }

    /// <summary>Another customer provisioned for one test (the last-tenant-admin rule needs a known set of admins).</summary>
    public async Task<string> ProvisionAsync(string prefix, CancellationToken ct)
    {
        var code = prefix + _fx.Suffix;
        await _fx.ProvisionAsync(code, ct);
        return code;
    }

    public Task<NpgsqlConnection> OwnerAsync(string? code = null, CancellationToken ct = default) => _fx.OpenTenantAsync(code ?? Code, TenantLogins.Owner, ct);

    public string Token(Guid userId, string? code = null) => _fx.Token(code ?? Code, user: userId);

    // ------------------------------------------------------------------ HTTP

    public Task<Answer> GetAsync(Guid user, string path, CancellationToken ct, string? code = null) => SendAsync(HttpMethod.Get, user, path, null, code, ct);

    public Task<Answer> PostAsync(Guid user, string path, object? body, CancellationToken ct, string? code = null) => SendAsync(HttpMethod.Post, user, path, body ?? new { }, code, ct);

    public Task<Answer> PutAsync(Guid user, string path, object body, CancellationToken ct, string? code = null) => SendAsync(HttpMethod.Put, user, path, body, code, ct);

    public Task<Answer> PatchAsync(Guid user, string path, object body, CancellationToken ct, string? code = null) => SendAsync(HttpMethod.Patch, user, path, body, code, ct);

    public Task<Answer> SendDeleteAsync(Guid user, string path) => SendAsync(HttpMethod.Delete, user, path, null, null, CancellationToken.None);

    public Task<Answer> DeleteAsync(Guid user, string path, CancellationToken ct, string? code = null) => SendAsync(HttpMethod.Delete, user, path, null, code, ct);

    /// <summary>A read that names the client in a request header (the answer must not depend on it: one set of services for every client, GHR-12).</summary>
    public Task<Answer> GetAsClientAsync(Guid user, string path, string client, CancellationToken ct) => SendAsync(HttpMethod.Get, user, path, null, null, ct, ("X-Client", client));

    /// <summary>A registered phone of the user with a session of its own, the password not proven again (S1.74d, R-2684): its id, its session and a read as that phone.</summary>
    public async Task<(Guid Device, Guid Session, Func<string, Task<Answer>> GetAsync, Func<HttpMethod, string, object?, Task<Answer>> SendAsync)> PhoneAsync(Guid user, CancellationToken ct)
    {
        var (device, session, now) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Clock.UtcNow);
        await ExecAsync("""
            insert into iam.devices (id, user_id, install_id_hash, platform, app_version, label, trust_state, risk_signals, registered_at, last_seen_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, 'android', '1.4.0', 'Test phone', 'trusted', '{}'::jsonb, $4, $4, $4, $2, $4, $2)
            """, ct, device, user, "h-" + Guid.NewGuid().ToString("N"), now);
        await ExecAsync("""
            insert into iam.sessions (id, user_id, issued_at, last_seen_at, expires_at, refresh_token_hash, device_id, created_at, created_by) values ($1, $2, $3, $3, $4, $5, $6, $3, $2)
            """, ct, session, user, now, now.AddDays(30), "r-" + Guid.NewGuid().ToString("N"), device);
        return (device, session, path => AsPhoneAsync(HttpMethod.Get, path, null), AsPhoneAsync);

        async Task<Answer> AsPhoneAsync(HttpMethod method, string path, object? body)
        {
            using var client = TenancyFixture.Client(App, TenancyFixture.HostOf(Code), _fx.SessionToken(Code, user, session, device));
            using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = body is null ? null : JsonContent.Create(body, options: JsonSerializerOptions.Web) };
            using var response = await client.SendAsync(request, ct);
            return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }
    }

    private async Task<Answer> SendAsync(HttpMethod method, Guid user, string path, object? body, string? code, CancellationToken ct, (string Name, string Value)? header = null)
    {
        using var client = TenancyFixture.Client(App, TenancyFixture.HostOf(code ?? Code), Token(user, code));
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (header is { } h)
        {
            request.Headers.TryAddWithoutValidation(h.Name, h.Value);
        }

        if (body is not null)
        {
            request.Content = body is string json ? new StringContent(json, System.Text.Encoding.UTF8, "application/json") : JsonContent.Create(body, options: JsonSerializerOptions.Web);
        }

        using var response = await client.SendAsync(request, ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    // ------------------------------------------------------------------ users, roles, scopes (written as the database owner would)

    public static DateOnly Day(DateTimeOffset now) => DateOnly.FromDateTime(now.UtcDateTime);

    public DateOnly Today => Day(Clock.UtcNow);

    /// <summary>An active user holding the given baseline roles for all companies.</summary>
    public async Task<Guid> UserAsync(CancellationToken ct, string? code = null, params string[] roleCodes)
    {
        var id = Guid.CreateVersion7();
        var name = "acc" + Guid.NewGuid().ToString("N")[..12];
        await using var c = await OwnerAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.users (id, username, email, display_name, language, time_zone, is_system, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $2 || '@access.test', $2, 'en', 'Asia/Karachi', false, 'active', now(), $3, now(), $3)
            """, ct, id, name, BaselineSeed.SystemUserId);
        foreach (var role in roleCodes)
        {
            await AssignAsync(c, id, await RoleIdAsync(c, role, ct), null, Today.AddDays(-1), null, ct);
        }

        return id;
    }

    public static async Task<Guid> RoleIdAsync(NpgsqlConnection c, string code, CancellationToken ct) =>
        await ScalarAsync<Guid>(c, "select id from iam.roles where code = $1 and not is_deleted", ct, code);

    public async Task<Guid> RoleIdAsync(string code, CancellationToken ct, string? tenantCode = null)
    {
        await using var c = await OwnerAsync(tenantCode, ct);
        return await RoleIdAsync(c, code, ct);
    }

    /// <summary>A customer role with permissions, data scopes (resource → scope code or data_scopes id) and field rules.</summary>
#pragma warning disable CA1068 // test helper: the token first keeps the many role definitions in the tests readable
    public async Task<Guid> RoleAsync(CancellationToken ct, string[] permissions, (string Resource, object Scope)[]? scopes = null, (string Resource, string Field, string Access)[]? fields = null, string? code = null)
    {
        var id = Guid.CreateVersion7();
        await using var c = await OwnerAsync(code, ct);
        await ExecAsync(c, """
            insert into iam.roles (id, code, name_i18n, source, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Test role"}', 'tenant', now(), $3, now(), $3)
            """, ct, id, "r" + Guid.NewGuid().ToString("N")[..12], BaselineSeed.SystemUserId);
        await ExecAsync(c, "insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2)", ct, id, permissions);
        Assert.Equal(permissions.Length, await ScalarAsync<long>(c, "select count(*) from iam.role_permissions where role_id = $1", ct, id));
        foreach (var (resource, scope) in scopes ?? [])
        {
            var scopeId = scope is Guid g ? g : await ScalarAsync<Guid>(c, "select id from iam.data_scopes where code = $1", ct, (string)scope);
            await ExecAsync(c, "insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) values ($1, $2, $3)", ct, id, resource, scopeId);
        }

        foreach (var (resource, field, access) in fields ?? [])
        {
            await ExecAsync(c, """
                insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, now(), $6, now(), $6)
                """, ct, Guid.CreateVersion7(), id, resource, field, access, BaselineSeed.SystemUserId);
        }

        return id;
    }
#pragma warning restore CA1068

    /// <summary>
    /// Somebody who may do what <paramref name="like"/> may, for every record, and whose role shows the salary class as masked (S1.93, R-2840): a masked amount is not shown, so every answer to them is as to
    /// somebody it is hidden from.
    /// </summary>
    public async Task<Guid> MaskedAsync(Guid like, CancellationToken ct)
    {
        var codes = await ScalarAsync<string[]>("""
            select array_agg(distinct p.code) from iam.user_roles ur join iam.role_permissions rp on rp.role_id = ur.role_id join iam.permissions p on p.id = rp.permission_id where ur.user_id = $1
            """, ct, like);
        var user = await UserAsync(ct);
        await AssignAsync(user, await RoleAsync(ct, codes, [("*", "all")], [("*", "class:salary", "masked")]), null, Today.AddDays(-1), null, ct);
        return user;
    }

    /// <summary>A data scope of a kind with parameters (definition JSON), as the scope designer (S1.13) will store it.</summary>
    public async Task<Guid> ScopeAsync(string kind, object definition, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        await using var c = await OwnerAsync(null, ct);
        await ExecAsync(c, """
            insert into iam.data_scopes (id, code, name_i18n, kind, definition, created_at, created_by, updated_at, updated_by)
            values ($1, $2, '{"en":"Test scope"}', $3, $4::jsonb, now(), $5, now(), $5)
            """, ct, id, "s" + Guid.NewGuid().ToString("N")[..12], kind, JsonSerializer.Serialize(definition), BaselineSeed.SystemUserId);
        return id;
    }

    public async Task<Guid> AssignAsync(Guid user, Guid role, Guid? company, DateOnly from, DateOnly? to, CancellationToken ct, string? code = null)
    {
        await using var c = await OwnerAsync(code, ct);
        return await AssignAsync(c, user, role, company, from, to, ct);
    }

    private static async Task<Guid> AssignAsync(NpgsqlConnection c, Guid user, Guid role, Guid? company, DateOnly from, DateOnly? to, CancellationToken ct)
    {
        var id = Guid.CreateVersion7();
        await ExecAsync(c, """
            insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, 'test', $5, $6, now(), $7, now(), $7)
            """, ct, id, user, role, company, from, to, BaselineSeed.SystemUserId);
        return id;
    }

    public async Task ExecAsync(string sql, CancellationToken ct, params object?[] values)
    {
        await using var c = await OwnerAsync(null, ct);
        await ExecAsync(c, sql, ct, values);
    }

    public async Task<T> ScalarAsync<T>(string sql, CancellationToken ct, params object?[] values)
    {
        await using var c = await OwnerAsync(null, ct);
        return await ScalarAsync<T>(c, sql, ct, values);
    }

    public static async Task ExecAsync(NpgsqlConnection c, string sql, CancellationToken ct, params object?[] values)
    {
#pragma warning disable CA2100 // test SQL text
        await using var command = new NpgsqlCommand(sql, c);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task<T> ScalarAsync<T>(NpgsqlConnection c, string sql, CancellationToken ct, params object?[] values)
    {
#pragma warning disable CA2100 // test SQL text
        await using var command = new NpgsqlCommand(sql, c);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }

        return (T)(await command.ExecuteScalarAsync(ct))!;
    }

    // ------------------------------------------------------------------ business rows (any generated table, as RowFactory writes them)

    /// <summary>
    /// The customer's default company, created by provisioning with the customer's code. (Not "the oldest company": rows
    /// written by <see cref="RowFactory"/> carry a fixed creation date in the past.)
    /// </summary>
    public Task<Guid> DefaultCompanyAsync(CancellationToken ct) => ScalarAsync<Guid>("select id from org.companies where lower(code) = lower($1) and not is_deleted", ct, Code);

    /// <summary>Waits until <paramref name="one"/> waits for a lock this connection holds (the server says so; no time is guessed), or is over without.</summary>
    public async Task UntilBlockedByAsync(NpgsqlConnection holder, Task one, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(holder);
        ArgumentNullException.ThrowIfNull(one);
        while (!one.IsCompleted && await ScalarAsync<long>("select count(*) from pg_stat_activity where datname = current_database() and $1 = any(pg_blocking_pids(pid))", ct, holder.ProcessID) == 0)
        {
            await Task.Delay(20, ct);
        }
    }

    /// <summary>One committed row of a table with chosen values; company-scoped rows belong to <paramref name="company"/>.</summary>
    public async Task<IReadOnlyDictionary<string, object?>> RowAsync(string table, Guid company, IReadOnlyDictionary<string, object?>? overrides, CancellationToken ct)
    {
        await using var c = await OwnerAsync(null, ct);
        var expected = MigratedDatabases.Catalog.Tables.Single(t => t.Database == "tenant" && t.FullName == table);
        for (var attempt = 1; ; attempt++)
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            var factory = new RowFactory(c, tx, MigratedDatabases.Catalog, _counter, company, attempt - 1);
            try
            {
                var row = await factory.InsertAsync(expected, overrides, ct);
                await tx.CommitAsync(ct);
                _counter = factory.LastValue + 1;
                return row;
            }
            catch (PostgresException e) when (attempt < 6 && e.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ExclusionViolation)
            {
                await tx.RollbackAsync(ct);
                _counter = factory.LastValue + 1 + 997;
            }
        }
    }

    /// <summary>
    /// Makes a user the person of an employment (X4, R-3892): by the employment's own sign-in, or (<paramref name="elsewhere"/>) by a second employment of the same person in another company while this
    /// one has none. Answers the employment that carries the sign-in.
    /// </summary>
    public async Task<Guid> LinkAsync(Guid employment, Guid user, bool elsewhere, CancellationToken ct)
    {
        if (!elsewhere)
        {
            await ExecAsync("update hrm.employments set user_ref = $2, row_version = row_version + 1 where id = $1", ct, employment, user);
            return employment;
        }

        await ExecAsync("update hrm.employments set user_ref = null, row_version = row_version + 1 where id = $1", ct, employment);
        return await LinkSecondAsync(employment, user, ct);
    }

    /// <summary>Gives the person of an employment a second employment in another company with a sign-in of its own; the first keeps its sign-in.</summary>
    public async Task<Guid> LinkSecondAsync(Guid employment, Guid user, CancellationToken ct)
    {
        var person = await ScalarAsync<Guid>("select person_id from hrm.employments where id = $1", ct, employment);
        var row = await RowAsync("hrm.employments", await CompanyAsync(ct), new Dictionary<string, object?> { ["person_id"] = person, ["user_ref"] = user, ["status"] = "active", ["is_primary"] = false }, ct);
        return (Guid)row["id"]!;
    }

    /// <summary>
    /// A second person cannot be the person itself (X4, FR-XM-32): the open task of a request is not in the user's inbox and they decide it neither way; the request goes on waiting for somebody else, who is found.
    /// </summary>
    public async Task NotTheirsToDecideAsync(Guid user, Guid instance, CancellationToken ct)
    {
        var task = await ScalarAsync<Guid>("select id from wf.workflow_tasks where instance_id = $1 and status = 'pending' order by created_at limit 1", ct, instance);
        Assert.DoesNotContain(task.ToString(), (await GetAsync(user, "/api/wf/inbox", ct)).Body, StringComparison.Ordinal);
        foreach (var step in new[] { "claim", "approve", "reject", "return" })
        {
            Assert.NotEqual(System.Net.HttpStatusCode.OK, (await PostAsync(user, $"/api/wf/tasks/{task}/{step}", new { comment = "about me", reason = "about me" }, ct)).Status);
        }

        Assert.Equal("running", await ScalarAsync<string>("select status from wf.workflow_instances where id = $1", ct, instance));
        Assert.True(await ScalarAsync<bool>("select status = 'pending' and coalesce(assignee_user_id, $2) <> $2 or assignee_role_id is not null from wf.workflow_tasks where id = $1", ct, task, user), "the request waits for nobody else");
    }

    /// <summary>Makes two sign-ins one person: a further employment of the person of <paramref name="user"/> carries <paramref name="other"/>. Returns that employment (<see cref="UnlinkAsync"/> ends it).</summary>
    public async Task<Guid> OnePersonAsync(Guid user, Guid other, CancellationToken ct)
    {
        if (!await ScalarAsync<bool>("select exists (select 1 from hrm.employments where user_ref = $1)", ct, user))
        {
            await RowAsync("hrm.employments", await CompanyAsync(ct), new Dictionary<string, object?> { ["user_ref"] = user, ["status"] = "active", ["is_primary"] = true }, ct);
        }

        var person = await ScalarAsync<Guid>("select person_id from hrm.employments where user_ref = $1 limit 1", ct, user);
        var row = await RowAsync("hrm.employments", await CompanyAsync(ct), new Dictionary<string, object?> { ["person_id"] = person, ["user_ref"] = other, ["status"] = "active", ["is_primary"] = false }, ct);
        return (Guid)row["id"]!;
    }

    /// <summary>Takes the sign-in away again, so that the user is nobody of this person.</summary>
    public Task UnlinkAsync(Guid employment, CancellationToken ct) => ExecAsync("update hrm.employments set user_ref = null, row_version = row_version + 1 where id = $1", ct, employment);

    /// <summary>A new company (its default branch is created by the database, rule SC-2).</summary>
    public async Task<Guid> CompanyAsync(CancellationToken ct)
    {
        var row = await RowAsync("org.companies", Guid.Empty, new Dictionary<string, object?> { ["status"] = "active" }, ct);
        return (Guid)row["id"]!;
    }
}

/// <summary>Gives a test request the caller address named in <c>X-Test-Remote-Address</c> (the in-process test server has none), before anything reads it.</summary>
public sealed class TestRemoteAddressFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((context, nextMiddleware) =>
        {
            if (context.Request.Headers.TryGetValue("X-Test-Remote-Address", out var value) && System.Net.IPAddress.TryParse(value.ToString(), out var address))
            {
                context.Connection.RemoteIpAddress = address;
            }

            return nextMiddleware(context);
        });
        next(app);
    };
}
