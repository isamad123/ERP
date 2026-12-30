using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Erp.Kernel.Contracts.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Entitlements;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Notifications.Push.Relay;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Entitlements;

/// <summary>What the online steps did for one customer: the state word of each (<see cref="LicenceServiceStates"/>), or null when the step was not due.</summary>
public sealed record LicenceOnlineOutcome(string Code, string? Activation, string? Usage, int? AppliedVersion, string? Error);

/// <summary>
/// The installation's side of FR-KRN-ENT-11 (slice S1.74a2, rulings R-1260, R-1378): on premises only, and for each step only while the customer has consented to it
/// (<see cref="LicenceConsent"/>; both off by default), at most once a day:
/// <list type="bullet">
/// <item><b>activation</b>: the licence id and version installed go to the vendor's licence service; a newer file it answers is taken exactly as an upload is
/// (<see cref="EntitlementApplier"/>: vendor key built into the release, version, customer, revocation; a file this installation refuses is kept out and said so);</item>
/// <item><b>revocation list</b> (FR-KRN-ENT-10, with activation's consent): the vendor's signed list is read from <c>Licence:RevocationUrl</c> (https, no default) and applied
/// exactly as <c>licence revocation-list apply</c> (verified with a revocation key built into the release); a listed licence in force makes the customer read-only;</item>
/// <item><b>usage report</b>: this month's counts from cp.usage_meters (written by the hourly licence loop) go to the vendor: counts only, never a name or a value of the business.</item>
/// </list>
/// Requests are signed by the installation key registered at the push relay (<c>Push:Relay:*</c>), the same key and headers as push. Each step is recorded in the
/// customer's security events with its state word (and, for the report, the counts sent), so the customer sees exactly what left the installation. It runs in the
/// API host's background (<c>LicenceOnlineService</c>), whose console login may apply a licence (the worker's login may not, R-578), and by <c>licence online</c>.
/// </summary>
public sealed class LicenceOnline(ControlPlaneOptions options, ISecretStore secrets, IClock clock, MigrationSet migrations, PushRelayClientOptions? relay,
    HttpMessageHandler? handler = null, Action? applied = null, Uri? revocationList = null) : IDisposable
{
    /// <summary>A step is not repeated within this time unless forced.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(20);

    /// <summary>The applier's actor of a file taken online (no platform person on an installation; the customer's own audit names the step).</summary>
    public const string Actor = "online-activation";

    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false }, disposeHandler: handler is null)
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    public async Task<IReadOnlyList<LicenceOnlineOutcome>> RunAsync(string? onlyTenantCode, bool force, CancellationToken cancellationToken)
    {
        if (options.DeploymentMode != DeploymentModes.OnPrem)
        {
            return []; // SaaS: the vendor holds the licence and the meters already
        }

        var codes = new List<string>();
        await using (var cp = new NpgsqlConnection(options.ConnectionString))
        {
            await cp.OpenAsync(cancellationToken).ConfigureAwait(false);
            codes.AddRange(await Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformDb.ReadAsync(cp, null, """
                select t.code from cp.tenants t join cp.tenant_databases d on d.tenant_id = t.id and d.env_type = 'production'
                where t.status in ('active', 'suspended', 'offboarding') and d.status in ('ready', 'migrating') and ($1::text is null or t.code = $1) order by t.code
                """, r => r.GetString(0), cancellationToken, onlyTenantCode).ConfigureAwait(false));
        }

        var outcomes = new List<LicenceOnlineOutcome>();
        foreach (var code in codes)
        {
            try
            {
                outcomes.Add(await OneAsync(code, force, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                outcomes.Add(new LicenceOnlineOutcome(code, null, null, null, e.Message));
            }
        }

        return outcomes;
    }

    public void Dispose() => _http.Dispose();

    private async Task<LicenceOnlineOutcome> OneAsync(string code, bool force, CancellationToken ct)
    {
        var now = clock.UtcNow;
        await using var cp = new NpgsqlConnection(options.ConnectionString);
        await cp.OpenAsync(ct).ConfigureAwait(false);
        var tenant = await TenantDirectory.FindByCodeAsync(cp, code, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"Customer {code} is not registered.");
        await using var customer = await TenantProvisioner.OpenTenantAsync(secrets, tenant, TenantLogins.Owner, ct).ConfigureAwait(false);
        var activationOn = await ConsentAsync(customer, LicenceConsent.OnlineActivation, ct).ConfigureAwait(false);
        var usageOn = await ConsentAsync(customer, LicenceConsent.UsageReporting, ct).ConfigureAwait(false);
        var activationDue = activationOn && (force || await DueAsync(customer, LicenceEvents.OnlineActivation, now, ct).ConfigureAwait(false));
        var usageDue = usageOn && (force || await DueAsync(customer, LicenceEvents.UsageReported, now, ct).ConfigureAwait(false));
        if (!activationDue && !usageDue)
        {
            return new LicenceOnlineOutcome(code, activationOn ? null : LicenceServiceStates.Off, usageOn ? null : LicenceServiceStates.Off, null, null);
        }

        var keys = relay is null ? null : new InstallationKeyStore(relay, secrets);
        var key = keys is null ? null : await keys.GetAsync(ct).ConfigureAwait(false);
        string? activation = null, usage = null;
        int? appliedVersion = null;
        if (activationDue)
        {
            var installed = tenant.Entitlements.OrderByDescending(e => e.Version).FirstOrDefault();
            var details = new JsonObject { ["installed_version"] = installed?.Version, ["licence_id"] = installed?.LicenceId?.ToString() };
            if (installed is null)
            {
                activation = LicenceServiceStates.Refused;
                details["problem"] = "no licence installed";
            }
            else
            {
                (activation, appliedVersion) = await ActivateAsync(code, key, installed, details, ct).ConfigureAwait(false);
            }

            if (revocationList is not null)
            {
                details["revocation_list"] = await RevocationListAsync(ct).ConfigureAwait(false);
            }

            details["state"] = activation;
            await RecordAsync(customer, LicenceEvents.OnlineActivation, activation, details, now, ct).ConfigureAwait(false);
        }

        if (usageDue)
        {
            var period = UsageMeters.Period(Erp.Kernel.Domain.Entitlements.LicenceStates.Today(now, Erp.Kernel.Domain.Entitlements.LicenceStates.Zone(
                await CustomerLicence.TimeZoneAsync(customer, null, DateOnly.FromDateTime(now.UtcDateTime), ct).ConfigureAwait(false))));
            var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var (meter, value) in await Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole.PlatformDb.ReadAsync(cp, null, "select meter_key, value from cp.usage_meters where tenant_id = $1 and period = $2",
                         r => (r.GetString(0), r.GetInt64(1)), ct, tenant.TenantId, period).ConfigureAwait(false))
            {
                counts[meter] = value;
            }

            var details = new JsonObject { ["period"] = period, ["counts"] = new JsonObject(counts.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)c.Value))) };
            if (counts.Count == 0)
            {
                usage = LicenceServiceStates.Refused;
                details["problem"] = "no readings for the month yet";
            }
            else if (key is not { IsActive: true })
            {
                usage = relay is null ? LicenceServiceStates.NotConfigured : LicenceServiceStates.NotRegistered;
            }
            else
            {
                var reply = await SendAsync(LicenceServiceProtocol.UsagePath, LicenceServiceProtocol.UsageBody(period, counts), key, ct).ConfigureAwait(false);
                usage = reply is null ? LicenceServiceStates.Unreachable : LicenceServiceStates.Of(reply.Status);
                details["status"] = reply?.Status;
                details["problem"] = reply is { Status: >= 300 } ? PushRelayClientRules.ReadProblem(reply.Text).Error : null;
            }

            details["state"] = usage;
            await RecordAsync(customer, LicenceEvents.UsageReported, usage, details, now, ct).ConfigureAwait(false);
        }

        return new LicenceOnlineOutcome(code, activation ?? (activationOn ? null : LicenceServiceStates.Off), usage ?? (usageOn ? null : LicenceServiceStates.Off), appliedVersion, null);
    }

    private async Task<(string State, int? Applied)> ActivateAsync(string code, InstallationKey? key, EntitlementRecord installed, JsonObject details, CancellationToken ct)
    {
        if (key is not { IsActive: true })
        {
            return (relay is null ? LicenceServiceStates.NotConfigured : LicenceServiceStates.NotRegistered, null);
        }

        var reply = await SendAsync(LicenceServiceProtocol.ActivationPath, LicenceServiceProtocol.ActivationBody(installed.LicenceId, installed.Version), key, ct).ConfigureAwait(false);
        if (reply is null)
        {
            return (LicenceServiceStates.Unreachable, null);
        }

        details["status"] = reply.Status;
        if (reply.Status is < 200 or >= 300)
        {
            details["problem"] = PushRelayClientRules.ReadProblem(reply.Text).Error;
            return (LicenceServiceStates.Of(reply.Status), null);
        }

        string? file;
        try
        {
            file = JsonNode.Parse(reply.Text ?? "{}")?["file"]?.GetValue<string>();
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            details["problem"] = "answer unreadable";
            return (LicenceServiceStates.Refused, null);
        }

        if (file is null)
        {
            return (LicenceServiceStates.UpToDate, null);
        }

        try
        {
            // Exactly the upload's checks (ENT-08): a file this installation would refuse from a person it refuses from the vendor too.
            var result = await new EntitlementApplier(options, secrets, clock, migrations).ApplyAsync(EntitlementApplier.CustomerUpload(Actor), code, file, ct).ConfigureAwait(false);
            applied?.Invoke();
            details["applied_version"] = result.Version;
            details["applied_status"] = result.Status;
            return (LicenceServiceStates.Applied, result.Version);
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or FormatException or System.Text.Json.JsonException)
        {
            details["problem"] = e.Message;
            return (LicenceServiceStates.ApplyRefused, null);
        }
    }

    /// <summary>Reads and applies the vendor's signed revocation list; the state word: <c>applied:listed/new</c>, <c>unreachable</c> or <c>refused</c>.</summary>
    private async Task<string> RevocationListAsync(CancellationToken ct)
    {
        string text;
        try
        {
            using var response = await _http.GetAsync(revocationList, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 4 * 1024 * 1024)
            {
                return LicenceServiceStates.Refused;
            }

            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
        {
            return LicenceServiceStates.Unreachable;
        }

        try
        {
            var result = await new LicenceRevocations(options, secrets, clock).ApplyListAsync(text, ct).ConfigureAwait(false);
            if (result.CustomersNowReadOnly.Count > 0)
            {
                applied?.Invoke();
            }

            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"applied:{result.Listed}/{result.Added}");
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or FormatException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            return LicenceServiceStates.Refused;
        }
    }

    private async Task<PushRelayReply?> SendAsync(string path, byte[] body, InstallationKey key, CancellationToken ct)
    {
        using var signing = key.Open();
        using var request = PushRelayHttp.Build(relay!, path, body, key.KeyId, signing, clock.UtcNow.ToUnixTimeSeconds(), PushRelayHttp.NewNonce());
        return await PushRelayHttp.SendAsync(_http, request, ct).ConfigureAwait(false);
    }

    /// <summary>The customer's consent: the tenant value of the setting, else its default (false).</summary>
    private static async Task<bool> ConsentAsync(NpgsqlConnection customer, string key, CancellationToken ct) =>
        await IdentityDb.ScalarAsync<bool?>(customer, null, """
            select coalesce((select (value #>> '{}')::boolean from cfg.setting_values where setting_key = $1 and layer = 'tenant' and scope_id is null),
                            (select (default_value #>> '{}')::boolean from cfg.settings where key = $1), false)
            """, ct, key).ConfigureAwait(false) == true;

    private static async Task<bool> DueAsync(NpgsqlConnection customer, string eventType, DateTimeOffset now, CancellationToken ct)
    {
        var last = await IdentityDb.ScalarAsync<DateTime?>(customer, null, "select max(occurred_at) from aud.security_events where event_type = $1", ct, eventType).ConfigureAwait(false);
        return last is not { } at || now - new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) >= Interval;
    }

    private static async Task RecordAsync(NpgsqlConnection customer, string eventType, string state, JsonObject details, DateTimeOffset now, CancellationToken ct)
    {
        var severity = state is LicenceServiceStates.Applied or LicenceServiceStates.UpToDate or LicenceServiceStates.Reported ? Erp.Kernel.Infrastructure.Audit.Severities.Info : Erp.Kernel.Infrastructure.Audit.Severities.Warning;
        await using var tx = await customer.BeginTransactionAsync(ct).ConfigureAwait(false);
        await CustomerLicence.RecordAsync(customer, tx, eventType, severity, details, BaselineSeed.SystemUserId, now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }
}
