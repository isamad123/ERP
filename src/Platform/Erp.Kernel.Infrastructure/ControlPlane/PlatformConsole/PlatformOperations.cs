using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Application.ControlPlane.PlatformConsole;
using Erp.Kernel.Contracts.Packs;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Entitlements;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.PlatformConsole;

/// <summary>
/// What the console needs beyond the sign-in tables (slice S1.17b, R-099): the control-plane login that may change customers (the second login of
/// R-099; the same string as the sign-in login when none is set), the folder of the migration scripts (provisioning and module installs), the backup
/// folder and key, the PostgreSQL tools folder, the console's own host names (never a customer domain) and the address the smoke test calls.
/// Settings: <c>ConnectionStrings:ControlPlaneConsole</c>, <c>Migrations:Root</c>, <c>Backup:Folder</c>, <c>ERP_BACKUP_KEY</c>, <c>Backup:PostgresBin</c>,
/// <c>Platform:SmokeTest:BaseAddress</c> (docs/runbooks/platform-console.md).
/// </summary>
public sealed record PlatformConsoleOptions(
    ControlPlaneOptions Customers, string? MigrationsRoot, string? BackupFolder, string? BackupKey, string? PostgresBin, IReadOnlyList<string> ConsoleHosts, string? SmokeBaseAddress);

/// <summary>Asks a customer's host for a path and gives the status code (the smoke test's reachability checks); null when nothing answered.</summary>
public interface IPlatformHttpProbe
{
    Task<int?> StatusAsync(string host, string path, CancellationToken cancellationToken);
}

/// <summary>The default probe: HTTPS to the customer's own host name, or to <c>Platform:SmokeTest:BaseAddress</c> with the customer's host in the Host header (a load balancer on a private network).</summary>
public sealed class HttpPlatformProbe(string? baseAddress) : IPlatformHttpProbe
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };

    public async Task<int?> StatusAsync(string host, string path, CancellationToken cancellationToken)
    {
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(baseAddress ?? $"https://{host}"), path));
            message.Headers.Host = host;
            using var response = await Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return (int)response.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            return null;
        }
    }
}

/// <summary>Background operations of this host and their progress in memory (a restart forgets them; the platform audit keeps what happened).</summary>
public sealed class PlatformOperationRegistry
{
    internal sealed class Run(string kind, string code, IReadOnlyList<string> steps, DateTimeOffset startedAt)
    {
        private readonly object _gate = new();
        private readonly List<string> _done = [];

        public string Kind { get; } = kind;

        public string Code { get; } = code;

        public IReadOnlyList<string> Steps { get; } = steps;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public string Status { get; private set; } = "running";

        public string? FailedStep { get; private set; }

        public string? Error { get; private set; }

        public IReadOnlyList<string>? Places { get; private set; }

        public DateTimeOffset? EndedAt { get; private set; }

        public JsonElement? Smoke { get; private set; }

        public void StepDone(string step)
        {
            lock (_gate)
            {
                _done.Add(step);
            }
        }

        public void Succeed(DateTimeOffset at, JsonElement? smoke = null)
        {
            lock (_gate)
            {
                Status = "succeeded";
                EndedAt = at;
                Smoke = smoke;
            }
        }

        /// <remarks>G31: <paramref name="places"/> are the tables and columns a refused masking names; never a value.</remarks>
        public void Fail(DateTimeOffset at, string error, IReadOnlyList<string>? places = null)
        {
            lock (_gate)
            {
                Status = "failed";
                EndedAt = at;
                Error = error;
                Places = places;
                FailedStep = Steps.FirstOrDefault(s => !_done.Contains(s, StringComparer.Ordinal));
            }
        }

        public PlatformOperationState State()
        {
            lock (_gate)
            {
                return new PlatformOperationState(Kind, Code, Status, Steps, [.. _done], Status == "running" ? Steps.FirstOrDefault(s => !_done.Contains(s, StringComparer.Ordinal)) : null,
                    FailedStep, Error, StartedAt, EndedAt, Smoke, Places);
            }
        }
    }

    private readonly ConcurrentDictionary<string, Run> _runs = new(StringComparer.Ordinal);

    internal bool TryStart(string kind, string code, IReadOnlyList<string> steps, DateTimeOffset now, out Run run)
    {
        var key = kind + ":" + code;
        var fresh = new Run(kind, code, steps, now);
        while (true)
        {
            if (_runs.TryGetValue(key, out var existing))
            {
                if (existing.Status == "running")
                {
                    run = existing;
                    return false;
                }

                if (_runs.TryUpdate(key, fresh, existing))
                {
                    run = fresh;
                    return true;
                }
            }
            else if (_runs.TryAdd(key, fresh))
            {
                run = fresh;
                return true;
            }
        }
    }

    internal Run? Find(string kind, string code) => _runs.TryGetValue(kind + ":" + code, out var run) ? run : null;
}

/// <summary>
/// Creating a customer from the console and the other operations that take a while (FR-ADM-PLT-02, FR-ADM-PLT-11; slice S1.17b Build items 7 and 9).
/// Provisioning is the S1.03 provisioner, unchanged: idempotent under its lock, so the wizard's "retry" is the same call. It runs in the
/// host's background; the wizard reads its progress. After the provisioner, the customer's first administrator gets the invitation by e-mail
/// (never shown to vendor staff) and the smoke test of ruling Q6 runs. Backup now is <see cref="TenantBackup"/>.
/// </summary>
public sealed class PlatformOperations(PlatformConsoleOptions console, ControlPlaneOptions apiOptions, ISecretStore secrets, IClock clock, PlatformOperationRegistry registry,
    IPlatformMailer mailer, IPlatformHttpProbe probe, IReadOnlyList<IPackObjectHandler> packHandlers, CancellationToken stopping) : IPlatformOperations
{
    private static readonly string[] SizeProfiles = ["micro", "sme", "mid", "enterprise"];

    public static readonly IReadOnlyList<string> ProvisionSteps = [.. TenantProvisioner.Steps, "invitation"];

    private ControlPlaneOptions Customers => console.Customers;

    private MigrationSet Migrations => console.MigrationsRoot is { Length: > 0 } root ? MigrationSet.FromRoot(root) : throw new InvalidOperationException("Migrations:Root is not set.");

    public async Task<IReadOnlyList<PlatformClusterRow>> ClustersAsync(PlatformCaller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        return await PlatformDb.ReadAsync(c, null, """
            select cl.name, cl.region_code, cl.status, (select count(*) from cp.tenant_databases d where d.db_cluster_id = cl.id), cl.max_databases
            from cp.db_clusters cl order by cl.name
            """, r => new PlatformClusterRow(r.GetString(0), r.GetString(1), r.GetString(2), (int)r.GetInt64(3), r.GetInt32(4)), cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<PlatformEditionDraft>> EditionDraftsAsync(PlatformCaller caller, string? code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        IReadOnlyList<PlatformEditionDraft> drafts = [.. EntitlementTemplates.Editions.Select(edition =>
        {
            var template = EntitlementTemplates.Load(edition);
            var payload = new System.Text.Json.Nodes.JsonObject
            {
                ["tenant"] = code?.Trim().ToLowerInvariant() ?? string.Empty, ["version"] = 1, ["edition"] = edition, ["effective_from"] = today, ["expires_at"] = null, ["claims"] = template["claims"]!.DeepClone(),
            };
            return new PlatformEditionDraft(edition, JsonSerializer.SerializeToElement(payload));
        })];
        return Task.FromResult(drafts);
    }

    public async Task<PlatformOperationResult> StartProvisioningAsync(PlatformCaller caller, PlatformProvisionRequest body, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(request);
        var (provision, errors) = await ValidateAsync(body, cancellationToken).ConfigureAwait(false);
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        if (provision is null)
        {
            await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.provision.start", null, new { code = body.Code, errors }, PlatformAudit.Refused, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
            return PlatformOperationResult.Refused(PlatformErrors.ProvisioningInvalid, errors);
        }

        if (!registry.TryStart("provision", provision.Code, ProvisionSteps, clock.UtcNow, out var run))
        {
            return new PlatformOperationResult(true, State: run.State()); // already running: the same call is a no-op
        }

        await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.provision.start", null, new { code = provision.Code, cluster = provision.ClusterName, hosts = provision.Hosts }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        var actor = new PlatformActor(caller.UserId, caller.Email, caller.Role);
        _ = Task.Run(() => RunProvisioningAsync(actor, provision, run, request, stopping), CancellationToken.None);
        return new PlatformOperationResult(true, State: run.State());
    }

    public async Task<PlatformOperationState?> ProvisioningStateAsync(PlatformCaller caller, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var key = code.Trim().ToLowerInvariant();
        if (registry.Find("provision", key) is { } run)
        {
            return run.State();
        }

        // After a restart of the host: what the audit knows (steps done since the last start; the failure, if any).
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var rows = await PlatformDb.ReadAsync(c, null, """
            select a.action, a.occurred_at, a.details ->> 'error' from cp.platform_audit a join cp.tenants t on t.id = a.tenant_id
            where t.code = $1 and a.action like 'tenant.provision%' order by a.occurred_at, a.id
            """, r => (Action: r.GetString(0), At: r.GetFieldValue<DateTimeOffset>(1), Error: r.IsDBNull(2) ? null : r.GetString(2)), cancellationToken, key).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var done = rows.Where(r => r.Action.StartsWith("tenant.provision.", StringComparison.Ordinal) && r.Action != "tenant.provision.failed").Select(r => r.Action["tenant.provision.".Length..]).Distinct(StringComparer.Ordinal).ToList();
        var failed = rows[^1].Action == "tenant.provision.failed";
        var complete = done.Contains("activate", StringComparer.Ordinal);
        return new PlatformOperationState("provision", key, complete ? "succeeded" : failed ? "failed" : "unknown", ProvisionSteps, done, null,
            failed ? ProvisionSteps.FirstOrDefault(s => !done.Contains(s, StringComparer.Ordinal)) : null, failed ? rows[^1].Error : null, rows[0].At, rows[^1].At, null);
    }

    public async Task<PlatformSmokeResult?> SmokeTestAsync(PlatformCaller caller, string code, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        var key = code.Trim().ToLowerInvariant();
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var tenantId = await PlatformDb.ScalarAsync<Guid?>(c, null, "select id from cp.tenants where code = $1", cancellationToken, key).ConfigureAwait(false);
        if (tenantId is null)
        {
            return null;
        }

        var result = await SmokeAsync(key, tenantId.Value, invitationSent: null, cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.smoke_test", tenantId, new { code = key, passed = result.Passed, checks = result.Checks.Select(k => new { k.Name, k.Passed }) },
            result.Passed ? PlatformAudit.Success : PlatformAudit.Failed, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<PlatformOperationResult> StartBackupAsync(PlatformCaller caller, string code, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        var key = code.Trim().ToLowerInvariant();
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var tenant = (await PlatformDb.ReadAsync(c, null, "select id, status from cp.tenants where code = $1", r => (Id: r.GetGuid(0), Status: r.GetString(1)), cancellationToken, key).ConfigureAwait(false)).Cast<(Guid Id, string Status)?>().FirstOrDefault();
        string? error = tenant is null ? PlatformErrors.TenantUnknown
            : tenant.Value.Status is not ("active" or "suspended" or "offboarding") ? PlatformErrors.TenantState
            : console.BackupFolder is not { Length: > 0 } || console.BackupKey is not { Length: > 0 } ? PlatformErrors.BackupNotConfigured
            : null;
        if (error is not null)
        {
            await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.backup.start", tenant?.Id, new { code = key, error }, PlatformAudit.Refused, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
            return error == PlatformErrors.TenantUnknown ? PlatformOperationResult.Missing : PlatformOperationResult.Refused(error);
        }

        if (!registry.TryStart("backup", key, ["backup"], clock.UtcNow, out var run))
        {
            return PlatformOperationResult.Refused(PlatformErrors.BackupBusy);
        }

        await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.backup.start", tenant!.Value.Id, new { code = key }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        var actor = new PlatformActor(caller.UserId, caller.Email, caller.Role);
        _ = Task.Run(() => RunBackupAsync(actor, key, tenant.Value.Id, run, stopping), CancellationToken.None);
        return new PlatformOperationResult(true, State: run.State());
    }

    public Task<PlatformOperationState?> BackupStateAsync(PlatformCaller caller, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return Task.FromResult(registry.Find("backup", code.Trim().ToLowerInvariant())?.State());
    }

    public async Task<PlatformOperationResult> SetLegalHoldAsync(PlatformCaller caller, string code, bool hold, string? reason, PlatformRequestInfo request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        var key = code.Trim().ToLowerInvariant();
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var tenantId = await PlatformDb.ScalarAsync<Guid?>(c, null, "select id from cp.tenants where code = $1", cancellationToken, key).ConfigureAwait(false);
        if (tenantId is null)
        {
            return PlatformOperationResult.Missing;
        }

        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
        {
            await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.legal_hold", tenantId, new { code = key, hold, error = PlatformErrors.ReasonRequired }, PlatformAudit.Refused, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
            return PlatformOperationResult.Refused(PlatformErrors.ReasonRequired);
        }

        await new TenantLifecycle(Customers, clock, apiOptions).SetLegalHoldAsync(new PlatformActor(caller.UserId, caller.Email, caller.Role), key, hold, reason.Trim(), cancellationToken).ConfigureAwait(false);
        await PlatformAudit.WriteAsync(c, null, clock, caller.UserId, "platform.legal_hold", tenantId, new { code = key, hold }, PlatformAudit.Success, request.IpAddress, request.CorrelationId, cancellationToken).ConfigureAwait(false);
        return new PlatformOperationResult(true);
    }

    // ------------------------------------------------------------------ provisioning

    private async Task<(ProvisioningRequest? Request, IReadOnlyList<string> Errors)> ValidateAsync(PlatformProvisionRequest b, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var code = b.Code?.Trim().ToLowerInvariant() ?? string.Empty;
        try
        {
            TenantCodes.Validate(code);
        }
        catch (ArgumentException)
        {
            errors.Add("code");
        }

        var name = b.Name?.Trim();
        var legal = b.LegalName?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 200)
        {
            errors.Add("name");
        }

        if (string.IsNullOrEmpty(legal) || legal.Length > 200)
        {
            errors.Add("legalName");
        }

        var country = b.CountryCode?.Trim().ToUpperInvariant();
        if (country is not { Length: 2 } || !country.All(char.IsAsciiLetterUpper))
        {
            errors.Add("countryCode");
        }

        var currency = b.CurrencyCode?.Trim().ToUpperInvariant();
        if (currency is not { Length: 3 } || !currency.All(char.IsAsciiLetterUpper))
        {
            errors.Add("currencyCode");
        }

        if (b.SizeProfile is null || !SizeProfiles.Contains(b.SizeProfile, StringComparer.Ordinal))
        {
            errors.Add("sizeProfile");
        }

        var hosts = (b.Hosts ?? []).Select(h => h.Trim().ToLowerInvariant()).Where(h => h.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (hosts.Count == 0 || hosts.Any(h => h.Length > 253 || Uri.CheckHostName(h) != UriHostNameType.Dns || !h.Contains('.', StringComparison.Ordinal) && h != "localhost") || hosts.Intersect(console.ConsoleHosts, StringComparer.OrdinalIgnoreCase).Any())
        {
            errors.Add("hosts");
        }

        var adminEmail = b.AdminEmail?.Trim().ToLowerInvariant();
        if (!PlatformEmails.IsValid(adminEmail))
        {
            errors.Add("adminEmail");
        }

        if (string.IsNullOrWhiteSpace(b.AdminName) || b.AdminName.Length > 200)
        {
            errors.Add("adminName");
        }

        string? region = null;
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        if (b.Cluster is { Length: > 0 })
        {
            region = (await PlatformDb.ReadAsync(c, null, "select region_code from cp.db_clusters where name = $1 and status = 'active'", r => r.GetString(0), cancellationToken, b.Cluster).ConfigureAwait(false)).FirstOrDefault();
        }

        if (region is null)
        {
            errors.Add("cluster");
        }

        if (hosts.Count > 0 && await PlatformDb.ScalarAsync<bool>(c, null, "select exists (select 1 from cp.tenant_domains d join cp.tenants t on t.id = d.tenant_id where d.host = any($1) and t.code <> $2)", cancellationToken, hosts.ToArray(), code).ConfigureAwait(false))
        {
            errors.Add("hosts");
        }

        SignedEntitlement? signed = null;
        try
        {
            signed = SignedEntitlement.Parse(b.SignedEntitlementJson ?? string.Empty);
            if (!string.Equals(signed.Payload.Tenant, code, StringComparison.Ordinal))
            {
                errors.Add("entitlement");
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or FormatException or ArgumentException)
        {
            errors.Add("entitlement");
        }

        if (errors.Count > 0 || signed is null)
        {
            return (null, errors.Distinct(StringComparer.Ordinal).ToList());
        }

        return (new ProvisioningRequest(code, name!, hosts, region!, country!, currency!, b.SizeProfile!, b.Cluster!, legal!, adminEmail!, b.AdminName!.Trim(), b.SignedEntitlementJson!, "saas", "en", b.Packs), []);
    }

    private async Task RunProvisioningAsync(PlatformActor actor, ProvisioningRequest request, PlatformOperationRegistry.Run run, PlatformRequestInfo info, CancellationToken stopping)
    {
        try
        {
            var provisioner = new TenantProvisioner(Customers, secrets, clock, Migrations) { PackHandlers = packHandlers };
            await provisioner.ProvisionAsync(actor, request, new Progress(run), stopping).ConfigureAwait(false);
            var invited = await InviteFirstAdminAsync(request, stopping).ConfigureAwait(false);
            run.StepDone("invitation");
            var tenantId = await TenantIdAsync(request.Code, stopping).ConfigureAwait(false);
            var smoke = await SmokeAsync(request.Code, tenantId, invited, stopping).ConfigureAwait(false);
            await using var c = await PlatformDb.OpenAsync(apiOptions, stopping).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(c, null, clock, actor.Id, "platform.provision.done", tenantId, new { code = request.Code, smoke = smoke.Passed, invitation = invited }, PlatformAudit.Success, info.IpAddress, info.CorrelationId, CancellationToken.None).ConfigureAwait(false);
            run.Succeed(clock.UtcNow, JsonSerializer.SerializeToElement(smoke, JsonSerializerOptions.Web));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || stopping.IsCancellationRequested)
        {
            // The provisioner already wrote tenant.provision.failed with the step; the words are kept short and are never a secret (connection strings never appear in them).
            run.Fail(clock.UtcNow, Short(ex.Message));
            await using var c = await PlatformDb.OpenAsync(apiOptions, CancellationToken.None).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(c, null, clock, actor.Id, "platform.provision.done", null, new { code = request.Code, error = Short(ex.Message) }, PlatformAudit.Failed, info.IpAddress, info.CorrelationId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private sealed class Progress(PlatformOperationRegistry.Run run) : IProvisioningProgress
    {
        public ValueTask StepCompletedAsync(string stepName, CancellationToken cancellationToken)
        {
            run.StepDone(stepName);
            return ValueTask.CompletedTask;
        }
    }

    private async Task<bool> InviteFirstAdminAsync(ProvisioningRequest request, CancellationToken cancellationToken)
    {
        var link = await new FirstAdminActivation(Customers, secrets, clock, Migrations).IssueAsync(request.Code, cancellationToken).ConfigureAwait(false);
        return link is not null && await mailer.SendCustomerAdminInvitationAsync(request.AdminEmail, request.AdminDisplayName, request.Name, link.Url, link.ExpiresAt, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Guid> TenantIdAsync(string code, CancellationToken cancellationToken)
    {
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        return await PlatformDb.ScalarAsync<Guid>(c, null, "select id from cp.tenants where code = $1", cancellationToken, code).ConfigureAwait(false);
    }

    /// <summary>
    /// Ruling Q6: every domain resolves to this customer, its database answers, its health endpoint and its sign-in page answer on its own host name,
    /// and the first administrator's invitation went out (<paramref name="invitationSent"/>; checked as "an invited administrator is waiting" when null).
    /// </summary>
    private async Task<PlatformSmokeResult> SmokeAsync(string code, Guid tenantId, bool? invitationSent, CancellationToken cancellationToken)
    {
        var checks = new List<PlatformSmokeCheck>();
        await using var c = await PlatformDb.OpenAsync(apiOptions, cancellationToken).ConfigureAwait(false);
        var hosts = await PlatformDb.ReadAsync(c, null, "select host from cp.tenant_domains where tenant_id = $1 and tenant_database_id is null order by is_primary desc, host", r => r.GetString(0), cancellationToken, tenantId).ConfigureAwait(false);
        var directory = new TenantDirectory(Customers);
        ResolvedTenant? resolved = null;
        var wrong = new List<string>();
        foreach (var host in hosts)
        {
            var found = await directory.FindByHostAsync(host, cancellationToken).ConfigureAwait(false);
            resolved ??= found;
            if (found is null || found.Code != code)
            {
                wrong.Add(host);
            }
        }

        checks.Add(new PlatformSmokeCheck("domains", hosts.Count > 0 && wrong.Count == 0, hosts.Count == 0 ? "no domain" : wrong.Count == 0 ? string.Join(", ", hosts) : "does not resolve: " + string.Join(", ", wrong)));
        bool database;
        string? detail = null;
        try
        {
            await using var ro = await TenantProvisioner.OpenTenantAsync(secrets, resolved ?? throw new InvalidOperationException("no tenant"), TenantLogins.ReadOnly, cancellationToken).ConfigureAwait(false);
            database = await Sql.ScalarAsync<long>(ro, null, "select count(*) from meta.schema_history", cancellationToken).ConfigureAwait(false) > 0;
            if (invitationSent is null)
            {
                await using var owner = await TenantProvisioner.OpenTenantAsync(secrets, resolved, TenantLogins.ReadOnly, cancellationToken).ConfigureAwait(false);
                invitationSent = await Sql.ScalarAsync<long>(owner, null, "select count(*) from iam.users where status = 'invited' and not is_system and not is_deleted", cancellationToken).ConfigureAwait(false) > 0;
            }
        }
        catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
        {
            database = false;
            detail = Short(ex.Message);
        }

        checks.Add(new PlatformSmokeCheck("database", database, detail));
        var primary = hosts.FirstOrDefault();
        var health = primary is null ? null : await probe.StatusAsync(primary, "/health", cancellationToken).ConfigureAwait(false);
        checks.Add(new PlatformSmokeCheck("health", health is >= 200 and < 300, health?.ToString(CultureInfo.InvariantCulture)));
        var page = primary is null ? null : await probe.StatusAsync(primary, "/", cancellationToken).ConfigureAwait(false);
        checks.Add(new PlatformSmokeCheck("sign_in_page", page is >= 200 and < 300, page?.ToString(CultureInfo.InvariantCulture)));
        checks.Add(new PlatformSmokeCheck("invitation", invitationSent == true, invitationSent == true ? null : "not sent"));
        return new PlatformSmokeResult(code, checks.All(k => k.Passed), checks);
    }

    // ------------------------------------------------------------------ backup

    private async Task RunBackupAsync(PlatformActor actor, string code, Guid tenantId, PlatformOperationRegistry.Run run, CancellationToken stopping)
    {
        var path = Path.Combine(console.BackupFolder!, $"{code}-{clock.UtcNow.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.erpbak");
        try
        {
            Directory.CreateDirectory(console.BackupFolder!);
            await new TenantBackup(Customers, secrets, clock, console.PostgresBin).BackupAsync(actor, code, path, BackupCipher.KeyFromSetting(console.BackupKey), stopping).ConfigureAwait(false);
            run.StepDone("backup");
            run.Succeed(clock.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || stopping.IsCancellationRequested)
        {
            run.Fail(clock.UtcNow, Short(ex.Message));
            await using var c = await PlatformDb.OpenAsync(apiOptions, CancellationToken.None).ConfigureAwait(false);
            await PlatformAudit.WriteAsync(c, null, clock, actor.Id, "platform.backup.failed", tenantId, new { code, error = Short(ex.Message) }, PlatformAudit.Failed, null, null, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static string Short(string text) => text.Length <= 300 ? text : text[..300];
}
