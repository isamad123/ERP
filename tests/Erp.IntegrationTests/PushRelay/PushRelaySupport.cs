using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.PlatformConsole;
using Erp.IntegrationTests.Tenancy;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.PushRelay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Erp.IntegrationTests.PushRelay;

/// <summary>
/// The rig of the push relay tests (slice S1.77a): an API host with the relay switched on, running on a login that is a member of <c>cp_relay</c> only (R-771),
/// with a provider double in place of FCM that records what it was handed, a log capture, and the harness's console people. Installations sign their requests
/// with real P-256 keys through <see cref="PushRelayProtocol"/>, as the S1.77b adapter will.
/// </summary>
public sealed class RelayRig : IAsyncDisposable
{
    public const int PerMinute = 3;
    public const int PerDay = 5;
    public const int WindowSeconds = 300;

    private RelayRig(PlatformHarness harness, FakeProvider provider, LogCapture logs, string relayConnection)
    {
        H = harness;
        Provider = provider;
        Logs = logs;
        RelayConnection = relayConnection;
    }

    public PlatformHarness H { get; }

    public FakeProvider Provider { get; }

    public LogCapture Logs { get; }

    /// <summary>The relay's own login (member of <see cref="ControlPlaneAdmin.RelayRole"/> only).</summary>
    public string RelayConnection { get; }

    public TestClock Clock => H.Clock;

    public TenancyFixture Fx => H.Fixture;

    public static async Task<RelayRig> StartAsync(TenancyFixture fx, CancellationToken ct, IReadOnlyDictionary<string, string?>? overrides = null)
    {
        var login = "erp_cprel_" + Guid.NewGuid().ToString("N")[..10];
        await using (var admin = new NpgsqlConnection(fx.AdminConnectionString))
        {
            await admin.OpenAsync(ct);
            await TenancyFixture.ExecAsync(admin, $"create role {login} login password 'cp-relay-test' in role {ControlPlaneAdmin.RelayRole}", ct);
        }

        var relay = new NpgsqlConnectionStringBuilder(fx.Options.ConnectionString) { Username = login, Password = "cp-relay-test" }.ConnectionString;
        var settings = new Dictionary<string, string?>
        {
            ["PushRelay:Enabled"] = "true",
            ["ConnectionStrings:ControlPlaneRelay"] = relay,
            ["PushRelay:RatePerMinute"] = PerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["PushRelay:RatePerDay"] = PerDay.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["PushRelay:NonceWindowSeconds"] = WindowSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["PushRelay:PurgeMinutes"] = "1440", // the purge is run by the tests themselves
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var provider = new FakeProvider();
        var logs = new LogCapture();
        var h = await PlatformHarness.StartAsync(fx, ct, settings: settings, extra: services =>
        {
            services.RemoveAll<PushRelayUpstream>();
            services.AddSingleton(new PushRelayUpstream(provider));
            services.AddSingleton<ILoggerProvider>(logs);
        });
        return new RelayRig(h, provider, logs, relay);
    }

    public ValueTask DisposeAsync() => H.DisposeAsync();

    /// <summary>A licence code no other test uses.</summary>
    public static string NewCode() => "rl" + Guid.NewGuid().ToString("N")[..10];

    /// <summary>A licence file signed with the fixture's entitlement key (as the vendor's issuer signs it), on-premises with the mobile apps add-on unless told otherwise.</summary>
    public string Licence(string code, int version = 1, bool mobileApps = true, string deployment = "on_prem", DateOnly? endsOn = null, DateOnly? from = null, ECDsa? signer = null,
        string? keyId = null)
    {
        var claims = TenancyFixture.Claims(["hrm"]);
        claims["deployment"] = deployment;
        claims["addons"] = mobileApps ? new JsonArray("mobile.apps") : new JsonArray();
        return Fx.Sign(new EntitlementPayload(code, version, "business", from ?? new DateOnly(2026, 11, 1), endsOn, claims), signer, keyId);
    }

    public Installation NewInstallation(string code) => new(this, code, "k" + Guid.NewGuid().ToString("N")[..12]);

    /// <summary>
    /// Opens a registration window for <paramref name="code"/> as the fixture's platform admin would on the console (review S1.77 H1): without one a key registers
    /// with the licence alone only by rotation. The console path itself is tested in <c>PushRelayTests</c>.
    /// </summary>
    public async Task OpenWindowAsync(string code, CancellationToken ct)
    {
        await using var cp = await OpenAsync(ct);
        var now = Clock.UtcNow;
        await TenancyFixture.ExecAsync(cp, """
            insert into cp.push_relay_windows (id, licence_code, opened_by, opened_at, closes_at, reason, created_at, created_by, updated_at, updated_by, row_version)
            values ($1, $2, $3, $4, $5, 'test window', $4, $3, $4, $3, 1)
            """, ct, Guid.CreateVersion7(now), code, Fx.Admin.Id, now, now.AddHours(1));
    }

    /// <summary>A signed POST to the relay on the console host (or <paramref name="host"/>); every part can be overridden to build a bad request.</summary>
    public async Task<Answer> PostAsync(string path, byte[] body, string keyId, ECDsa key, long? time = null, string? nonce = null, string? host = null, string? signedPath = null,
        byte[]? signedBody = null, Action<HttpRequestHeaders>? headers = null, CancellationToken ct = default)
    {
        var at = time ?? Clock.UtcNow.ToUnixTimeSeconds();
        var once = nonce ?? NewNonce();
        var signature = PushRelayProtocol.Sign(key, PushRelayProtocol.StringToSign("POST", signedPath ?? path, keyId, at, once, signedBody ?? body));
        using var client = TenancyFixture.Client(H.App, host ?? TenancyFixture.ConsoleHost);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add(PushRelayProtocol.KeyHeader, keyId);
        request.Headers.Add(PushRelayProtocol.TimeHeader, at.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add(PushRelayProtocol.NonceHeader, once);
        request.Headers.Add(PushRelayProtocol.SignatureHeader, Convert.ToBase64String(signature));
        headers?.Invoke(request.Headers);
        using var response = await client.SendAsync(request, ct);
        return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    public static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');

    public static byte[] Json(object value) => JsonSerializer.SerializeToUtf8Bytes(value);

    public async Task<NpgsqlConnection> OpenAsync(CancellationToken ct) => await H.OpenControlPlaneAsync(ct);

    /// <summary>The provider double: records every message it is handed and answers <see cref="Outcome"/>.</summary>
    public sealed class FakeProvider : IPushProvider
    {
        public ConcurrentQueue<PushMessage> Sent { get; } = new();

        public PushDelivery Outcome { get; set; } = PushDelivery.Delivered;

        public string Code => "fcm";

        public Task<PushDelivery> SendAsync(PushMessage message, CancellationToken cancellationToken)
        {
            Sent.Enqueue(message);
            return Task.FromResult(Outcome);
        }
    }

    public sealed class LogCapture : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(LogCapture owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Lines.Enqueue($"{category}: {formatter(state, exception)} {exception}");
        }
    }
}

/// <summary>An on-premises installation of a test: its licence code, its key id and P-256 key, and signed calls to the relay.</summary>
public sealed class Installation(RelayRig rig, string code, string keyId) : IDisposable
{
    public ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public string Code => code;

    public string KeyId => keyId;

    public byte[] PublicKey => Key.ExportSubjectPublicKeyInfo();

    /// <summary>Registers this key with <paramref name="licence"/>; a rotation names the key it replaces and carries that key's endorsement.</summary>
    public Task<Answer> RegisterAsync(string licence, Installation? replaces = null, ECDsa? endorser = null, CancellationToken ct = default)
    {
        var time = rig.Clock.UtcNow.ToUnixTimeSeconds();
        var nonce = RelayRig.NewNonce();
        var body = new JsonObject { ["licence"] = licence, ["keyId"] = keyId, ["publicKey"] = Convert.ToBase64String(PublicKey) };
        if (replaces is not null)
        {
            body["replacesKeyId"] = replaces.KeyId;
            body["endorsement"] = Convert.ToBase64String(PushRelayProtocol.Sign(endorser ?? replaces.Key, PushRelayProtocol.EndorsementToSign(code, keyId, PublicKey, time, nonce)));
        }

        return rig.PostAsync(PushRelayProtocol.RegisterPath, Encoding.UTF8.GetBytes(body.ToJsonString()), keyId, Key, time, nonce, ct: ct);
    }

    /// <summary>Sends one message (a new notification id unless given).</summary>
    public Task<Answer> SendAsync(Guid? notificationId = null, string token = "device-token-0001", string link = "/leave/requests/1", string? nonce = null, long? time = null, CancellationToken ct = default) =>
        rig.PostAsync(PushRelayProtocol.SendPath, RelayRig.Json(Message(notificationId ?? Guid.CreateVersion7(), token, link)), keyId, Key, time, nonce, ct: ct);

    public static object Message(Guid id, string token = "device-token-0001", string link = "/leave/requests/1") =>
        new { notificationId = id.ToString("D"), token, titleKey = "notifications.push.hrm.leave_request.approved", link, language = "ur" };

    public void Dispose() => Key.Dispose();
}
