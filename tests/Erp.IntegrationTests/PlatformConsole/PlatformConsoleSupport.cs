using System.Net;
using System.Net.Http.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Infrastructure;
using Erp.IntegrationTests.Notifications;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Domain.Identity;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Erp.IntegrationTests.PlatformConsole;

/// <summary>A platform user signed in through the console: its id, e-mail, authenticator secret and current tokens.</summary>
public sealed class PlatformPerson(Guid id, string email, string password, byte[] secret)
{
    public Guid Id => id;

    public string Email => email;

    public string Password => password;

    public byte[] Secret => secret;

    public string AccessToken { get; set; } = string.Empty;

    public string RefreshToken { get; set; } = string.Empty;
}

/// <summary>
/// Helpers of the platform console tests (slice S1.17a) over <see cref="TenancyFixture"/>: an API host with a clock the test
/// moves, the console host, and platform people made the way production makes them (an activation token, then activation
/// with a new password and the first authenticator code). Each test makes its own people, so tests pass alone and in any order.
/// </summary>
public sealed class PlatformHarness(TenancyFixture fx, WebApplication app, TestClock clock, TestMailServer mail) : IAsyncDisposable
{
    public const string Password = "Vendor-Staff-2026!";

    public TenancyFixture Fixture => fx;

    public TestClock Clock => clock;

    /// <summary>The operator relay of this host: every e-mail the console sends (activation links) arrives here (S1.17b).</summary>
    public TestMailServer Mail => mail;

    public WebApplication App => app;

    /// <summary>S1.63b: <paramref name="realAccess"/> runs the customers' endpoints on the real access engine (support grants are checked by it);
    /// <paramref name="filesRoot"/> gives the host a file store (a customer's file endpoints answer instead of failing on the missing configuration).</summary>
    /// <remarks>S1.77a: <paramref name="settings"/> are further host settings (the push relay's) and <paramref name="extra"/> adds services (a provider double, a log capture).</remarks>
    public static async Task<PlatformHarness> StartAsync(TenancyFixture fx, CancellationToken ct, bool realAccess = false, string? filesRoot = null,
        IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? extra = null)
    {
        var clock = new TestClock();
        var mail = new TestMailServer();
        var app = await fx.StartAppAsync(null, ct, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(clock);
            TestMailServer.Use(services, mail.Port);
            if (filesRoot is not null)
            {
                services.RemoveAll<Erp.Kernel.Infrastructure.Documents.IFileStore>();
                services.AddSingleton<Erp.Kernel.Infrastructure.Documents.IFileStore>(new Erp.Kernel.Infrastructure.Documents.LocalFolderFileStore(filesRoot));
            }

            extra?.Invoke(services);
        }, realAccess: realAccess, settings: settings);
        return new PlatformHarness(fx, app, clock, mail);
    }

    /// <summary>
    /// A host that can also create customers, apply entitlements and back them up (S1.17b): the migration scripts, a backup folder and key, a web root
    /// (the customers' sign-in page) and a probe that asks this very host the way the smoke test asks a customer's address in production.
    /// </summary>
    /// <summary>S1.63a: <paramref name="migrationsRoot"/> is a release of the test's own (a failing migration); <paramref name="extra"/> adds services (a log capture).</summary>
    public static async Task<PlatformHarness> StartOperationsAsync(TenancyFixture fx, CancellationToken ct, bool backups = true, string? migrationsRoot = null, Action<IServiceCollection>? extra = null,
        IReadOnlyDictionary<string, string?>? more = null)
    {
        var clock = new TestClock();
        var mail = new TestMailServer();
        var root = Directory.CreateTempSubdirectory("erp-s117b-web-").FullName;
        await File.WriteAllTextAsync(Path.Combine(root, "index.html"), "<!doctype html><title>sign in</title>", ct);
        var settings = new Dictionary<string, string?> { ["Migrations:Root"] = migrationsRoot ?? MigratedDatabases.Root, ["Web:Root"] = root };
        if (backups)
        {
            settings["Backup:Folder"] = Path.Combine(root, "backups");
            settings["ERP_BACKUP_KEY"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        }

        foreach (var (key, value) in more ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        WebApplication? self = null;
        var app = await fx.StartAppAsync(null, ct, services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(clock);
            TestMailServer.Use(services, mail.Port);
            services.RemoveAll<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.IPlatformHttpProbe>();
            services.AddSingleton<Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.IPlatformHttpProbe>(new AppProbe(() => self!));
            extra?.Invoke(services);
        }, settings: settings);
        self = app;
        return new PlatformHarness(fx, app, clock, mail) { WebRoot = root };
    }

    public string? WebRoot { get; private init; }

    private sealed class AppProbe(Func<WebApplication> app) : Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.IPlatformHttpProbe
    {
        public async Task<int?> StatusAsync(string host, string path, CancellationToken cancellationToken)
        {
            using var client = TenancyFixture.Client(app(), host);
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), cancellationToken);
            return (int)response.StatusCode;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        await mail.DisposeAsync();
        if (WebRoot is not null)
        {
            Directory.Delete(WebRoot, recursive: true);
        }
    }

    /// <summary>The activation token in the newest e-mail to <paramref name="email"/>: the only way a platform person ever receives it (S1.17b).</summary>
    public string? TokenMailedTo(string email)
    {
        var text = mail.To(email) is { Count: > 0 } sent ? sent[^1].TextBody : null;
        var match = text is null ? null : System.Text.RegularExpressions.Regex.Match(text, @"https://(?<host>[^/\s]+)/activate\?token=(?<token>\S+)");
        return match is { Success: true } ? Uri.UnescapeDataString(match.Groups["token"].Value) : null;
    }

    public string? HostMailedTo(string email)
    {
        var text = mail.To(email) is { Count: > 0 } sent ? sent[^1].TextBody : null;
        var match = text is null ? null : System.Text.RegularExpressions.Regex.Match(text, @"https://(?<host>[^/\s]+)/activate");
        return match is { Success: true } ? match.Groups["host"].Value : null;
    }

    public HttpClient Console(string? token = null) => TenancyFixture.Client(app, TenancyFixture.ConsoleHost, token);

    public async Task<Answer> PostAsync(string host, string path, object? body, string? token = null, CancellationToken ct = default)
    {
        using var client = TenancyFixture.Client(app, host, token);
        using var response = await client.PostAsJsonAsync(path, body ?? new { }, ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    public async Task<Answer> GetAsync(string host, string path, string? token = null, CancellationToken ct = default)
    {
        using var client = TenancyFixture.Client(app, host, token);
        using var response = await client.GetAsync(new Uri(path, UriKind.Relative), ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    public async Task<Answer> PostAsyncDelete(string path, string? token = null, CancellationToken ct = default)
    {
        using var client = TenancyFixture.Client(app, TenancyFixture.ConsoleHost, token);
        using var response = await client.DeleteAsync(new Uri(path, UriKind.Relative), ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    public Task<Answer> PostConsoleAsync(string path, object? body, string? token = null, CancellationToken ct = default) =>
        PostAsync(TenancyFixture.ConsoleHost, path, body, token, ct);

    public Task<Answer> GetConsoleAsync(string path, string? token = null, CancellationToken ct = default) =>
        GetAsync(TenancyFixture.ConsoleHost, path, token, ct);

    /// <summary>The authenticator's code for the clock's current step; moves the clock one step on first, so no code is reused.</summary>
    public string Code(byte[] secret)
    {
        clock.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        return Totp.Code(secret, Totp.StepAt(clock.UtcNow));
    }

    /// <summary>
    /// A new platform user with an activation token, as an admin's "add user" leaves it (the row and a link). The first platform
    /// admin of a real installation comes from the migrator's <c>platform admin-link</c>; tests make theirs here so each is independent.
    /// </summary>
    public async Task<(Guid Id, string Email, string Token)> InviteAsync(string role, CancellationToken ct)
    {
        var email = "p" + Guid.NewGuid().ToString("N")[..10] + "@vendor.test";
        var id = Guid.CreateVersion7(clock.UtcNow);
        var token = OpaqueTokens.New();
        await using var cp = await OpenControlPlaneAsync(ct);
        await TenancyFixture.ExecAsync(cp, """
            insert into cp.platform_users (id, email, display_name, role, mfa_enrolled, status, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'Test ' || $3, $3, false, 'active', $4, $1, $4, $1)
            """, ct, id, email, role, clock.UtcNow);
        await TenancyFixture.ExecAsync(cp, """
            insert into cp.platform_tokens (id, platform_user_id, purpose, token_hash, expires_at, used_at, created_at, created_by, updated_at, updated_by)
            values ($1, $2, 'activation', $3, $4, null, $5, $2, $5, $2)
            """, ct, Guid.CreateVersion7(clock.UtcNow), id, OpaqueTokens.Hash(token), clock.UtcNow.AddHours(72), clock.UtcNow);
        return (id, email, token);
    }

    /// <summary>Activates an activation link through the console: authenticator set up, password chosen, first session.</summary>
    public async Task<PlatformPerson> ActivateAsync(Guid id, string email, string token, CancellationToken ct)
    {
        var start = await PostConsoleAsync("/api/platform/auth/activation", new { token }, ct: ct);
        Assert.True(start.Status == HttpStatusCode.OK, start.Body);
        var secret = Base32.Decode(start.Text("secret")!);
        var done = await PostConsoleAsync("/api/platform/auth/activation/complete",
            new { token, newPassword = Password, deviceId = start.Json.GetProperty("deviceId").GetGuid(), code = Code(secret) }, ct: ct);
        Assert.True(done.Status == HttpStatusCode.OK, done.Body);
        return new PlatformPerson(id, email, Password, secret) { AccessToken = done.Text("accessToken")!, RefreshToken = done.Text("refreshToken")! };
    }

    /// <summary>A signed-in platform user of the role (a fresh person).</summary>
    public async Task<PlatformPerson> PersonAsync(string role, CancellationToken ct)
    {
        var (id, email, token) = await InviteAsync(role, ct);
        return await ActivateAsync(id, email, token, ct);
    }

    /// <summary>Signs in with password and authenticator; fails the test unless both steps pass.</summary>
    public async Task<Answer> SignInAsync(PlatformPerson person, CancellationToken ct)
    {
        var first = await PostConsoleAsync("/api/platform/auth/sign-in", new { email = person.Email, password = person.Password }, ct: ct);
        Assert.True(first.Status == HttpStatusCode.OK && first.Text("outcome") == "mfa_required", first.Body);
        var second = await PostConsoleAsync("/api/platform/auth/mfa", new { challengeToken = first.Text("challengeToken"), code = Code(person.Secret) }, ct: ct);
        Assert.True(second.Status == HttpStatusCode.OK, second.Body);
        person.AccessToken = second.Text("accessToken")!;
        person.RefreshToken = second.Text("refreshToken")!;
        return second;
    }

    public async Task<Guid> UserIdAsync(string email, CancellationToken ct)
    {
        await using var cp = await OpenControlPlaneAsync(ct);
        await using var command = new NpgsqlCommand("select id from cp.platform_users where email = $1 and not is_deleted", cp);
        command.Parameters.Add(new NpgsqlParameter { Value = email });
        return (Guid)(await command.ExecuteScalarAsync(ct))!;
    }

    public async Task<NpgsqlConnection> OpenControlPlaneAsync(CancellationToken ct)
    {
        var connection = new NpgsqlConnection(fx.Options.ConnectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    /// <summary>The person's audit rows (action and outcome), oldest first (rows of one moment by action: activation before its first sign-in).</summary>
    public async Task<List<(string Action, string? Outcome, string? Ip, Guid? Correlation)>> AuditOfAsync(Guid userId, CancellationToken ct)
    {
        await using var cp = await OpenControlPlaneAsync(ct);
        await using var command = new NpgsqlCommand("select action, outcome, host(ip_address), correlation_id from cp.platform_audit where platform_user_id = $1 order by occurred_at, action, id", cp);
        command.Parameters.Add(new NpgsqlParameter { Value = userId });
        var rows = new List<(string, string?, string?, Guid?)>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetGuid(3)));
        }

        return rows;
    }
}
