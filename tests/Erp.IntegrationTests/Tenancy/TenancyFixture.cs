using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Time;
using Erp.CodeGen.Dictionary;
using Erp.Host.Api;
using Erp.IntegrationTests.Infrastructure;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Secrets;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Erp.IntegrationTests.Tenancy;

/// <summary>
/// A real control plane, a real PostgreSQL cluster registered in it, and two customers provisioned end to end
/// (slice S1.03), served through the real API pipeline (<see cref="ApiHost"/>) on an in-process test server.
/// Permission checks, data scopes and field access are allow-all doubles unless a test asks for the real engine (S1.06).
/// </summary>
public sealed class TenancyFixture : IAsyncLifetime
{
    public const string Issuer = "https://id.erp.test";
    public const string Audience = "erp-api";

    private readonly PostgresFixture _server = new();
    private readonly List<string> _codes = [];
    private readonly ECDsa _tokenKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _entitlementKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private ScratchDatabase? _controlPlane;
    private string? _folder;
    private byte[] _secretsKey = [];

    public string Suffix { get; } = Guid.NewGuid().ToString("N")[..6].Replace('-', 'x');

    public IClock Clock { get; } = new SystemClock();

    public ControlPlaneOptions Options { get; private set; } = null!;

    public EncryptedFileSecretStore Secrets { get; private set; } = null!;

    public MigrationSet Migrations { get; } = MigrationSet.FromRoot(MigratedDatabases.Root);

    public PlatformActor Admin { get; private set; } = null!;

    public string ClusterName => "it-" + Suffix;

    public string AdminConnectionString => _server.ConnectionString;

    /// <summary>
    /// R-578: the worker host's control-plane login, a member of <see cref="ControlPlaneAdmin.WorkerRole"/> only (as <c>install.sh</c> makes
    /// <c>erp_cp_worker</c>). Every worker the tests build (<c>JobRig</c>) connects with it, so the job suite runs on the narrow rights.
    /// </summary>
    public string WorkerControlPlane { get; private set; } = null!;

    /// <summary>R-578: <see cref="Options"/> with the worker's login, for the worker's components run on their own (licence refresh).</summary>
    public ControlPlaneOptions WorkerOptions => new() { ConnectionString = WorkerControlPlane, HostCacheSeconds = 0, StatementTimeoutSeconds = 30 };

    /// <summary>The name of the login of <see cref="WorkerControlPlane"/>.</summary>
    public string WorkerLogin => "erp_cpw_" + Suffix;

    internal const string WorkerLoginPassword = "cp-worker-test";

    /// <summary>
    /// G31 (R-3469): the API host's two control-plane logins, as <c>install.sh</c> makes them: one a member of <see cref="ControlPlaneAdmin.ApiRole"/> only
    /// (<c>erp_cp_api</c>), one of <see cref="ControlPlaneAdmin.ConsoleRole"/> only (<c>erp_cp_console</c>). Every API host the fixture starts uses them, so a console
    /// action that needs more than an installation gives fails here too. A test's own set-up by SQL keeps the owner login (<see cref="Options"/>).
    /// </summary>
    public string ApiControlPlane { get; private set; } = null!;

    public string ConsoleControlPlane { get; private set; } = null!;

    /// <summary>G31: <see cref="Options"/> with the API host's login, for its services run on their own.</summary>
    public ControlPlaneOptions ApiOptions => new() { ConnectionString = ApiControlPlane, HostCacheSeconds = 0, StatementTimeoutSeconds = 30 };

    /// <summary>G31: <see cref="Options"/> with the console's login for customer actions (provisioning, licences, fleet, test copies).</summary>
    public ControlPlaneOptions ConsoleOptions => new() { ConnectionString = ConsoleControlPlane, HostCacheSeconds = 0, StatementTimeoutSeconds = 30 };

    private string ApiLogin => "erp_cpa_" + Suffix;

    private string ConsoleLogin => "erp_cpc_" + Suffix;

    public WebApplication App { get; private set; } = null!;

    /// <summary>
    /// The host look-up cache of the API hosts this fixture starts (<c>Tenancy:HostCacheSeconds</c>). 0 (fresh look-ups)
    /// for tests that change the control plane with SQL; the isolation suite uses the production default so the cached
    /// path is probed too (S1.04 review finding 4).
    /// </summary>
    public int HostCacheSeconds { get; init; }

    /// <summary>Forgets the host look-ups cached by <paramref name="app"/>, after a test changed the control plane with SQL.</summary>
    public static void ForgetCachedHosts(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        ((TenantDirectory)app.Services.GetRequiredService<Erp.Kernel.Application.ControlPlane.Tenancy.ITenantDirectory>()).Invalidate();
    }

    public string CodeA => "a" + Suffix;

    public string CodeB => "b" + Suffix;

    public static string HostOf(string code) => code + ".erp.test";

    /// <summary>The vendor platform console's host name in every API host the fixture starts (slice S1.17a, <c>Platform:HostNames</c>).</summary>
    public const string ConsoleHost = "console.erp.test";

    /// <summary>The secret-store file and its key, for the migrator's commands run in-process (slice S1.17a).</summary>
    public string SecretsFile => Path.Combine(_folder!, "secrets.bin");

    public string SecretsKeyBase64 => Convert.ToBase64String(_secretsKey);

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await _server.InitializeAsync();
        _controlPlane = await ScratchDatabase.CreateAsync(_server.ConnectionString, "erp_it_cp_" + Suffix, ct);
        _folder = Directory.CreateTempSubdirectory("erp-s103-").FullName;
        Options = new ControlPlaneOptions { ConnectionString = _controlPlane.ConnectionString, HostCacheSeconds = 0, StatementTimeoutSeconds = 30 };
        _secretsKey = RandomNumberGenerator.GetBytes(32);
        Secrets = new EncryptedFileSecretStore(Path.Combine(_folder, "secrets.bin"), _secretsKey);
        await TokenSigningKeys.EnsureAsync(Secrets, "it-" + Suffix, ct); // as the migrator's `migrate` command does (S1.05)
        await TokenSigningKeys.EnsureAsync(Secrets, "ck-" + Suffix, TokenSigningKeys.ConsolePrefix, ct); // the platform console's key (S1.17a)
        await Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformFieldKey.EnsureAsync(Secrets, ct);

        var admin = new ControlPlaneAdmin(Options, Secrets, Clock);
        Admin = await admin.BootstrapAsync(Migrations, "platform.admin@example.test", "Platform Admin", ct);
        await using (var serverAdmin = new NpgsqlConnection(_server.ConnectionString))
        {
            await serverAdmin.OpenAsync(ct);
            await ExecAsync(serverAdmin, $"create role {WorkerLogin} login password '{WorkerLoginPassword}' in role {ControlPlaneAdmin.WorkerRole}", ct);
            await ExecAsync(serverAdmin, $"create role {ApiLogin} login password '{WorkerLoginPassword}' in role {ControlPlaneAdmin.ApiRole}", ct);
            await ExecAsync(serverAdmin, $"create role {ConsoleLogin} login password '{WorkerLoginPassword}' in role {ControlPlaneAdmin.ConsoleRole}", ct);
        }

        WorkerControlPlane = new NpgsqlConnectionStringBuilder(Options.ConnectionString) { Username = WorkerLogin, Password = WorkerLoginPassword }.ConnectionString;
        ApiControlPlane = new NpgsqlConnectionStringBuilder(Options.ConnectionString) { Username = ApiLogin, Password = WorkerLoginPassword }.ConnectionString;
        ConsoleControlPlane = new NpgsqlConnectionStringBuilder(Options.ConnectionString) { Username = ConsoleLogin, Password = WorkerLoginPassword }.ConnectionString;
        var server = new NpgsqlConnectionStringBuilder(_server.ConnectionString);
        // Capacity 160 (S1.14a added three customers; was 120): the job tests of S1.11a give each test its own customer.
        await admin.AddClusterAsync(Admin, ClusterName, "pk-1", server.Host!, server.Port, 160, new DatabaseCredential(server.Username!, server.Password!), ct);
        await using (var serverAdmin = new NpgsqlConnection(_server.ConnectionString))
        {
            // X2 (R-3340): what `cluster add` does after it registered the server; the API hosts below never read the administrator's credential.
            await serverAdmin.OpenAsync(ct);
            await ClusterConsoleLogin.EnsureAsync(serverAdmin, Secrets, ClusterName, [], ct);
        }

        await admin.AddSigningKeyAsync(Admin, "it-" + Suffix, "entitlement", _entitlementKey.ExportSubjectPublicKeyInfo(), ct);

        await ProvisionAsync(CodeA, ct);
        await ProvisionAsync(CodeB, ct);

        // The test workflow module (slice S1.10a): its document types and outcome handlers, so the isolation suite can probe
        // the workflow endpoints with real requests (the production host has no document types yet).
        App = await StartAppAsync(null, ct, services =>
        {
            Workflow.WorkflowRig.RegisterTestModule(services);
            Documents.DocumentTestServices.Register(services, Path.Combine(_folder, "files")); // the file store of the isolation suite (S1.11c1)
            Sync.SyncTestSupport.Register(services); // S1.61b: the test sync entity, so the delta sync is probed with real rows
            Sync.RecordingPushProvider.Register(services); // S1.61b: a push provider adapter, so push tokens are accepted
            services.AddScoped<Erp.Kernel.Contracts.Documents.IAttachmentOwner, Sync.UserFilesOwner>(); // S1.61b: an owner for the probe of uploads
            services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, Access.TestRemoteAddressFilter>(); // S1.74a: the OAuth token probe names its caller address (an API client's allow list)
        });
    }

    /// <summary>
    /// Starts the real API pipeline (<see cref="ApiHost"/>) on an in-process test server against this fixture's control
    /// plane. <paramref name="configure"/> may map extra endpoints before the host starts (the S1.04 leak self-test).
    /// The caller disposes the returned host, except <see cref="App"/>, which the fixture disposes.
    /// </summary>
    /// <remarks><paramref name="realAccess"/>: keep the real access engine (slice S1.06) instead of the allow-all doubles.</remarks>
    /// <remarks><paramref name="controlPlaneConnectionString"/>: another control-plane login than <see cref="ApiControlPlane"/> (the relay's tests, a login of the test's own).</remarks>
    public async Task<WebApplication> StartAppAsync(Action<WebApplication>? configure, CancellationToken cancellationToken, Action<IServiceCollection>? extra = null, bool realAccess = false, string? controlPlaneConnectionString = null, IReadOnlyDictionary<string, string?>? settings = null, Action<IWebHostBuilder>? realServer = null)
    {
        var builder = WebApplication.CreateBuilder();
        if (realServer is null)
        {
            builder.WebHost.UseTestServer();
        }
        else
        {
            realServer(builder.WebHost); // a real Kestrel server for the browser tests (slice S1.12a)
        }

        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        // The isolation suite makes the database refuse thousands of cross-customer writes on purpose (answered 409);
        // EF Core logs each refusal as an error, which floods the CI log and hides real test failures.
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);
        builder.Configuration["ConnectionStrings:ControlPlane"] = controlPlaneConnectionString ?? ApiControlPlane;
        builder.Configuration["ConnectionStrings:ControlPlaneConsole"] = ConsoleControlPlane;
        builder.Configuration["Tenancy:HostCacheSeconds"] = HostCacheSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        builder.Configuration["Pdf:NoSandbox"] = "true"; // CI runners refuse Chromium's sandbox for a normal user; letters print PDFs in the isolation suite (S1.24b)
        builder.Configuration["Texts:ShippedPath"] = Texts.TextTestFiles.Path; // S1.19c: the shipped texts the override service checks against
        builder.Configuration["Settings:RefreshMilliseconds"] = "0"; // tests write settings with SQL and read them at once (S1.09a)
        builder.Configuration["Api:UsageFlushMilliseconds"] = "0"; // the API client counts are flushed on demand (ApiUsageRecorder.FlushAsync): a 10 s timer on the wall clock wrote windows between a test's calls and its own SQL (duplicate key, flaky; R-596)
        builder.Configuration["Auth:Issuer"] = Issuer;
        builder.Configuration["Auth:Audience"] = Audience;
        builder.Configuration["Auth:SigningPublicKeys:0"] = _tokenKey.ExportSubjectPublicKeyInfoPem();
        builder.Configuration["Platform:HostNames"] = ConsoleHost; // the vendor console (slice S1.17a)
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            builder.Configuration[key] = value; // further host settings, such as Web:Root (slice S1.12a)
        }

        var app = ApiHost.Build(builder, Secrets, services =>
        {
            if (!realAccess)
            {
                services.UseAllowAllAccess();
            }

            extra?.Invoke(services);
        });
        configure?.Invoke(app);
        await app.StartAsync(cancellationToken);
        return app;
    }

    public async ValueTask DisposeAsync()
    {
        var ct = CancellationToken.None;
        if (App is not null)
        {
            await App.DisposeAsync();
        }

        NpgsqlConnection.ClearAllPools();
        await using (var connection = await _server.OpenConnectionAsync(ct))
        {
            foreach (var code in _codes)
            {
                await ExecAsync(connection, $"drop database if exists {TenantLogins.DatabaseName(code)} with (force)", ct);
                await ExecAsync(connection, $"drop database if exists {RestoreTarget(code)} with (force)", ct);

                // S1.63b: a test's UAT or sandbox copies and their logins (a copy still holds default privileges of the customer's owner login).
                foreach (var env in new[] { "uat", "sandbox" })
                {
                    await ExecAsync(connection, $"drop database if exists {TenantLogins.EnvironmentDatabaseName(code, env)} with (force)", ct);
                    foreach (var (kind, _) in TenantLogins.All)
                    {
                        await ExecAsync(connection, $"drop role if exists {TenantLogins.EnvironmentLoginName(code, env, kind)}", ct);
                    }
                }
                foreach (var (kind, _) in TenantLogins.All)
                {
                    await ExecAsync(connection, $"drop role if exists {TenantLogins.LoginName(code, kind)}", ct);
                }
            }

            foreach (var login in new[] { WorkerLogin, ApiLogin, ConsoleLogin })
            {
                await ExecAsync(connection, $"drop role if exists {login}", ct);
            }

            foreach (var cluster in _consoleClusters.Prepend(ClusterName))
            {
                var login = ClusterConsoleLogin.NameOf(cluster);
                await ExecAsync(connection, $"do $do$ begin if exists (select 1 from pg_roles where rolname = '{login}') then drop owned by {login}; drop role {login}; end if; end $do$", ct);
            }
        }

        if (_controlPlane is not null)
        {
            await _controlPlane.DropAsync(ct);
        }

        Secrets?.Dispose();
        _tokenKey.Dispose();
        _entitlementKey.Dispose();
        if (_folder is not null)
        {
            Directory.Delete(_folder, recursive: true);
        }

        await _server.DisposeAsync();
    }

    private readonly List<string> _consoleClusters = [];

    /// <summary>Registers the test server under another name, as <c>cluster add</c> does: with the console's login of that name (slice X2, R-3340).</summary>
    public async Task AddServerAsync(string name, string region, CancellationToken ct, string? host = null)
    {
        var server = new NpgsqlConnectionStringBuilder(AdminConnectionString);
        DropConsoleLoginOf(name);
        await new ControlPlaneAdmin(Options, Secrets, Clock).AddClusterAsync(Admin, name, region, host ?? server.Host!, server.Port, 50, new DatabaseCredential(server.Username!, server.Password!), ct);
        var outcome = Assert.Single(await new ClusterCredentials(Options, Secrets, Secrets).ArrangeAsync(takeFromHosts: false, name, ct));
        Assert.False(outcome.Missing || outcome.Refused);
    }

    /// <summary>Another registered server name whose console login a test makes: dropped with the fixture.</summary>
    public void DropConsoleLoginOf(string cluster) => _consoleClusters.Add(cluster);

    public static string RestoreTarget(string code) => "erp_r_" + code;

    public string TempFile(string name) => Path.Combine(_folder!, name);

    public TenantProvisioner Provisioner(MigrationSet? migrations = null) => new(Options, Secrets, Clock, migrations ?? Migrations);

    public ProvisioningRequest Request(string code, IReadOnlyList<string>? modules = null, string? entitlementTenant = null, ECDsa? signer = null)
    {
        var payload = new EntitlementPayload(entitlementTenant ?? code, 1, "business", new DateOnly(2026, 11, 1), null, Claims(modules ?? ["hrm"]));
        var pem = (signer ?? _entitlementKey).ExportECPrivateKeyPem();
        var signed = SignedEntitlement.Sign(payload, "it-" + Suffix, pem);
        return new ProvisioningRequest(code, "Customer " + code.ToUpperInvariant(), [HostOf(code)], "pk-1", "PK", "PKR", "sme", ClusterName,
            "Customer " + code.ToUpperInvariant() + " (Private) Limited", "admin@" + code + ".example.test", "First Admin", signed.ToFileJson());
    }

    /// <summary>
    /// Claims in the S1.09b format (ruling Q1): every HR feature key when the hrm module is licensed, no limits unless given
    /// (a missing limit means no limit).
    /// </summary>
    public static JsonObject Claims(IReadOnlyList<string> modules, JsonObject? limits = null, IReadOnlyList<string>? features = null) => new()
    {
        ["deployment"] = "saas",
        ["modules"] = new JsonArray([.. modules.Select(m => (JsonNode)m)]),
        ["features"] = new JsonArray([.. (features ?? (modules.Contains("hrm") ? ["platform.base", "hrm.core", "hrm.payroll", "hrm.performance", "hrm.learning", "hrm.recruitment", "hrm.tasks", "hrm.relations", "hrm.field_trails"] : ["platform.base"])).Select(f => (JsonNode)f)]),
        ["packs"] = new JsonArray("pack.country.pk"),
        ["limits"] = limits ?? [],
    };

    /// <summary>Signs a payload with this fixture's registered entitlement key (or <paramref name="signer"/>), as the issuer would.</summary>
    public string Sign(EntitlementPayload payload, ECDsa? signer = null, string? keyId = null) =>
        SignedEntitlement.Sign(payload, keyId ?? "it-" + Suffix, (signer ?? _entitlementKey).ExportECPrivateKeyPem()).ToFileJson();

    public string EntitlementKeyId => "it-" + Suffix;

    /// <summary>The issuer's private key as a file the shipped <c>entitlement sign</c> reads (G31); the test deletes it with the fixture's folder.</summary>
    public async Task<string> EntitlementPrivateKeyFileAsync(CancellationToken cancellationToken)
    {
        var path = TempFile("issuer-key.pem");
        await File.WriteAllTextAsync(path, _entitlementKey.ExportECPrivateKeyPem(), cancellationToken);
        return path;
    }

    /// <summary>
    /// Test shortcut: changes the stored claims of the customer's entitlement in force in the control plane (the source the
    /// API reads, S1.09b) at <paramref name="path"/>; a null value removes the entry. Returns the claims before the change.
    /// </summary>
    public async Task<string> SetClaimAsync(string code, string path, JsonNode? value, CancellationToken cancellationToken)
    {
        await using var cp = await OpenControlPlaneAsync(cancellationToken);
        var before = await ScalarTextAsync(cp, "select e.claims::text from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where t.code = $1 and e.status not in ('superseded', 'scheduled')", cancellationToken, code);
        const string Where = "from cp.tenants t where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')";
        if (value is null)
        {
            await ExecAsync(cp, "update cp.entitlements e set claims = claims #- $2::text[] " + Where, cancellationToken, code, path.Split(','));
        }
        else
        {
            await ExecAsync(cp, "update cp.entitlements e set claims = jsonb_set(claims, $2::text[], $3::jsonb) " + Where, cancellationToken, code, path.Split(','), value.ToJsonString());
        }

        await ResignAsync(cp, code, cancellationToken);
        return before;
    }

    /// <summary>
    /// Test shortcut: moves the end date of the customer's entitlement in force so that today (Asia/Karachi) is
    /// <paramref name="daysAfterEnd"/> days after it (null: perpetual). With the default periods (30, 14, 30 days, ruling Q4):
    /// −29..0 Warning, 1..14 Grace, 15..44 Read-only, 45 on Locked. The state follows from the date (S1.09b).
    /// </summary>
    public async Task SetDaysAfterEndAsync(string code, int? daysAfterEnd, CancellationToken cancellationToken)
    {
        var today = Erp.Kernel.Domain.Entitlements.LicenceStates.Today(DateTimeOffset.UtcNow, Erp.Kernel.Domain.Entitlements.LicenceStates.Zone("Asia/Karachi"));
        await using var cp = await OpenControlPlaneAsync(cancellationToken);
        await ExecAsync(cp, """
            update cp.entitlements e set expires_at = $2, effective_from = least(e.effective_from, coalesce($2, e.effective_from))
            from cp.tenants t where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')
            """, cancellationToken, code, daysAfterEnd is { } d ? today.AddDays(-d) : DBNull.Value);
        await ResignAsync(cp, code, cancellationToken);
    }

    /// <summary>Puts back claims returned by <see cref="SetClaimAsync"/>.</summary>
    public async Task RestoreClaimsAsync(string code, string claims, CancellationToken cancellationToken)
    {
        await using var cp = await OpenControlPlaneAsync(cancellationToken);
        await ExecAsync(cp, "update cp.entitlements e set claims = $2::jsonb from cp.tenants t where t.id = e.tenant_id and t.code = $1 and e.status not in ('superseded', 'scheduled')", cancellationToken, code, claims);
        await ResignAsync(cp, code, cancellationToken);
    }

    /// <summary>
    /// After a test shortcut changed a stored entitlement by SQL, signs its rows again with this fixture's key, as the issuer would have signed them: since
    /// S1.74a-r1 (FR-KRN-ENT-07) the worker and the start-up check verify the stored file again, and a row changed after signing is no licence.
    /// </summary>
    public async Task ResignAsync(string code, CancellationToken cancellationToken)
    {
        await using var cp = await OpenControlPlaneAsync(cancellationToken);
        await ResignAsync(cp, code, cancellationToken);
    }

    private async Task ResignAsync(NpgsqlConnection cp, string code, CancellationToken cancellationToken)
    {
        var rows = new List<(Guid Id, EntitlementPayload Payload)>();
        await using (var command = new NpgsqlCommand("""
            select e.id, e.version, e.edition, e.effective_from, e.expires_at, e.claims::text, e.licence_id
            from cp.entitlements e join cp.tenants t on t.id = e.tenant_id where t.code = $1 and e.status <> 'superseded'
            """, cp))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = code });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add((reader.GetGuid(0), new EntitlementPayload(code, reader.GetInt32(1), reader.GetString(2), reader.GetFieldValue<DateOnly>(3),
                    reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4), JsonNode.Parse(reader.GetString(5))!.AsObject(), reader.IsDBNull(6) ? null : reader.GetGuid(6))));
            }
        }

        foreach (var (id, payload) in rows)
        {
            var signed = SignedEntitlement.Sign(payload, EntitlementKeyId, _entitlementKey.ExportECPrivateKeyPem());
            await ExecAsync(cp, "update cp.entitlements set signature = $2, signing_key_id = $3 where id = $1", cancellationToken, id, signed.Signature, EntitlementKeyId);
        }
    }

    public static async Task<string> ScalarTextAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params object[] values)
    {
#pragma warning disable CA2100 // test SQL text
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Remembers the code so the database and logins are dropped afterwards, even if provisioning fails.</summary>
    public void Track(string code)
    {
        lock (_codes) // provisioning race tests (R-031) start runs from parallel tasks
        {
            _codes.Add(code);
        }
    }

    public async Task<ProvisioningResult> ProvisionAsync(string code, CancellationToken cancellationToken, IProvisioningProgress? progress = null, MigrationSet? migrations = null)
    {
        Track(code);
        return await Provisioner(migrations).ProvisionAsync(Admin, Request(code), progress, cancellationToken);
    }

    public async Task<ResolvedTenant> TenantAsync(string code, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(Options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return (await TenantDirectory.FindByCodeAsync(connection, code, cancellationToken))!;
    }

    /// <summary>A connection to a customer database as one of its own logins.</summary>
    public async Task<NpgsqlConnection> OpenTenantAsync(string code, string loginKind, CancellationToken cancellationToken) =>
        await Provisioner().OpenTenantAsync(await TenantAsync(code, cancellationToken), loginKind, cancellationToken);

    public async Task<NpgsqlConnection> OpenControlPlaneAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(Options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    /// <summary>
    /// The settings a separately started API host process needs to serve this fixture's customers (slice S1.09a: a change
    /// made on one host is seen by another process): control plane, secret file and key, issuer, audience and the test
    /// token key. Settings left out keep their production defaults.
    /// </summary>
    public IReadOnlyDictionary<string, string> ApiProcessEnvironment() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ConnectionStrings__ControlPlane"] = ApiControlPlane,
        ["ConnectionStrings__ControlPlaneConsole"] = ConsoleControlPlane,
        ["ERP_SECRETS_FILE"] = Path.Combine(_folder!, "secrets.bin"),
        ["ERP_SECRETS_KEY"] = Convert.ToBase64String(_secretsKey),
        ["Auth__Issuer"] = Issuer,
        ["Auth__Audience"] = Audience,
        ["Auth__SigningPublicKeys__0"] = _tokenKey.ExportSubjectPublicKeyInfoPem(),
        ["Tenancy__HostCacheSeconds"] = "0",
    };

    /// <summary>An HTTP client whose requests carry the customer's host name.</summary>
    public HttpClient Client(string host, string? token = null) => Client(App, host, token);

    /// <summary>An HTTP client of <paramref name="app"/> whose requests carry the customer's host name.</summary>
    public static HttpClient Client(WebApplication app, string host, string? token = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        var client = app.GetTestClient();
        client.BaseAddress = new Uri("http://" + host);
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        ActsElsewhere.Mark(client);
        return client;
    }

    /// <summary>A token as the identity slice (S1.05) will issue it: signed, with the customer code and the user id.</summary>
    public string Token(string tenantCode, ECDsa? key = null, Guid? user = null, string? issuer = null)
    {
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Issuer,
            Audience = Audience,
            Subject = new ClaimsIdentity([new Claim("sub", (user ?? BaselineSeed.SystemUserId).ToString()), new Claim("tenant", tenantCode)]),
            NotBefore = now.AddMinutes(-1),
            Expires = now.AddMinutes(10),
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(key ?? _tokenKey), SecurityAlgorithms.EcdsaSha256),
        });
    }

    /// <summary>
    /// A customer token of a session (slice S1.61a): <c>sub</c>, <c>tenant</c> and <c>sid</c>, plus <c>did</c> for a device-bound session, signed with the
    /// fixture's trusted key, as the API's own issuer would make it.
    /// </summary>
    public string SessionToken(string tenantCode, Guid user, Guid session, Guid? device = null, TimeSpan? expiresIn = null)
    {
        var now = DateTime.UtcNow;
        List<Claim> claims = [new Claim("sub", user.ToString()), new Claim("tenant", tenantCode), new Claim("sid", session.ToString())];
        if (device is { } d)
        {
            claims.Add(new Claim("did", d.ToString()));
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Subject = new ClaimsIdentity(claims),
            NotBefore = now.AddMinutes(-1) + (expiresIn is { Ticks: < 0 } past ? past : TimeSpan.Zero), // S1.76a: a token that already ran out
            Expires = now + (expiresIn ?? TimeSpan.FromMinutes(10)),
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_tokenKey), SecurityAlgorithms.EcdsaSha256),
        });
    }

    public static async Task<long> CountAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params object[] values)
    {
#pragma warning disable CA2100 // test SQL text
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static async Task ExecAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params object[] values)
    {
#pragma warning disable CA2100 // test SQL text
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

[CollectionDefinition(Name)]
public sealed class TenancyGroup : ICollectionFixture<TenancyFixture>
{
    public const string Name = "Tenancy (S1.03)";
}
