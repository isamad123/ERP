using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Infrastructure.Resilience;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Contracts.Notifications;
using Erp.Kernel.Contracts.Sync;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Itg.FileExchange;
using Erp.Kernel.Infrastructure.Notifications.Email;
using Erp.Kernel.Infrastructure.Notifications.Push;
using Erp.Kernel.Infrastructure.Notifications.Push.Relay;
using Erp.Kernel.Application.ControlPlane.PushRelay;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Kernel.Infrastructure.Itg.Connectors;

/// <summary>E-mail (S1.11b2): the customer's own server or the operator's relay. The relay's address belongs to the operator and is not shown to the customer.</summary>
internal sealed class MailConnector(ITenantConnectionProvider tenant, ITenantContext context, IServiceProvider services) : IConnectorProvider
{
    public ConnectorDescription Description { get; } = new("email", "messaging", "operator", null, true,
    [
        new("provider", "connectors.field.provider", "choice", true), new("host", "connectors.field.host", "text", false), new("port", "connectors.field.port", "number", false),
        new("security", "connectors.field.security", "choice", false), new("username", "connectors.field.username", "text", false), new("from_address", "connectors.field.from_address", "text", true),
        new("password", "connectors.field.password", "secret", false),
    ]);

    public async Task<IReadOnlyList<ConnectorInstance>> InstancesAsync(CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var last = await IdentityDb.ScalarAsync<DateTime?>(c, null, "select max(updated_at) from ntf.outbound_messages where channel = 'email' and status = 'sent'", cancellationToken).ConfigureAwait(false);
        var row = (await ApiClientService.ReadAsync(c, null, "select id, provider, config::text, credentials_ref is not null from itg.connectors where kind = 'email' and lower(code) = $1 and status = 'active' and updated_by = $2",
            r => (Id: r.GetGuid(0), Provider: r.GetString(1), Config: r.GetString(2), Secret: r.GetBoolean(3)), cancellationToken, MailServerResolver.ConnectorCode, BaselineSeed.SystemUserId).ConfigureAwait(false)).SingleOrDefault();
        if (row.Provider is null)
        {
            // The API host may run without the operator's mail settings (they are the worker's); the relay is then listed without saying whether it is set, and the check answers.
            return [new ConnectorInstance(null, null, "active", new Dictionary<string, string?> { ["provider"] = "relay" }, null, Utc(last))];
        }

        using var doc = JsonDocument.Parse(row.Config);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["provider"] = row.Provider };
        foreach (var name in new[] { "host", "port", "security", "username", "from_address" })
        {
            if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                values[name] = v.ToString();
            }
        }

        return [new ConnectorInstance(row.Id, null, "active", values, row.Provider == "smtp" ? row.Secret : null, Utc(last))];
    }

    public async Task<ConnectorCheckResult> CheckAsync(Guid? instanceId, CancellationToken cancellationToken)
    {
        if (services.GetRequiredService<IOutboundGuard>().IsCopy)
        {
            return new(ConnectorOutcomes.Blocked);
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        if (await services.GetRequiredService<MailServerResolver>().ResolveAsync(c, context.TenantCode, cancellationToken).ConfigureAwait(false) is not { } server)
        {
            return new(ConnectorOutcomes.NotConfigured);
        }

        var breakers = services.GetRequiredService<ConnectorBreakers>();
        var key = EmailSendJob.BreakerKey(server);
        if (!breakers.MayTry(key, BreakerPolicy.Default, out var trial))
        {
            return new(ConnectorOutcomes.Paused);
        }

        bool reachable;
        try
        {
            reachable = await services.GetRequiredService<IMailServerCheck>().ReachableAsync(server, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            breakers.NoVerdict(key, trial); // the trial is given back, else a server that is well again would stay paused
            throw;
        }

        if (reachable)
        {
            breakers.Succeeded(key);
            return new(ConnectorOutcomes.Ok);
        }

        breakers.Failed(key, BreakerPolicy.Default, "errors.connector.unreachable");
        return new(ConnectorOutcomes.Failed, "errors.connector.unreachable");
    }

    internal static DateTimeOffset? Utc(DateTime? value) => value is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;
}

/// <summary>Push messages to phones (S1.77): sent directly or through the vendor's relay, as the operator configured the installation.</summary>
internal sealed class PushConnector(ITenantConnectionProvider tenant, IServiceProvider services) : IConnectorProvider
{
    public ConnectorDescription Description { get; } = new("push", "messaging", "operator", null, true,
        [new("provider", "connectors.field.provider", "choice", true), new("credential", "connectors.field.credential", "secret", true)]);

    public async Task<IReadOnlyList<ConnectorInstance>> InstancesAsync(CancellationToken cancellationToken)
    {
        if (!services.GetServices<IPushProvider>().Any())
        {
            return [];
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var last = await IdentityDb.ScalarAsync<DateTime?>(c, null, "select max(updated_at) from ntf.outbound_messages where channel = 'push' and status = 'sent'", cancellationToken).ConfigureAwait(false);
        return [new ConnectorInstance(null, null, "active", new Dictionary<string, string?> { ["provider"] = services.GetService<PushRelayRegistrar>() is null ? "direct" : "relay" }, null, MailConnector.Utc(last))];
    }

    public async Task<ConnectorCheckResult> CheckAsync(Guid? instanceId, CancellationToken cancellationToken)
    {
        if (services.GetRequiredService<IOutboundGuard>().IsCopy)
        {
            return new(ConnectorOutcomes.Blocked);
        }

        if (services.GetService<PushRelayRegistrar>() is { } relay)
        {
            // The relay answers only signed registrations and sends; the hourly licence refresh is its real check, and its last answer is the state.
            var status = await relay.StatusAsync(cancellationToken).ConfigureAwait(false);
            return status.Health switch
            {
                PushRelayClientHealth.Ok => new(ConnectorOutcomes.Ok),
                PushRelayClientHealth.NotRegistered => new(ConnectorOutcomes.NotConfigured, "hlt.relay.state." + status.Health),
                _ => new(ConnectorOutcomes.Failed, "hlt.relay.state." + status.Health),
            };
        }

        return services.GetServices<IPushProvider>().OfType<FcmPushProvider>().SingleOrDefault() is not { } fcm ? new(ConnectorOutcomes.NotConfigured)
            : await fcm.CanSignInAsync(cancellationToken).ConfigureAwait(false) ? new(ConnectorOutcomes.Ok) : new(ConnectorOutcomes.Failed, "errors.connector.sign_in_refused");
    }
}

/// <summary>SFTP servers of the scheduled file exchange (R-2070). The check signs in and opens the sign-in folder.</summary>
internal sealed class SftpConnector(ITenantConnectionProvider tenant, FolderOpener folders) : IConnectorProvider
{
    public ConnectorDescription Description { get; } = new("sftp", "file_exchange", "operator", null, true,
    [
        new("host", "connectors.field.host", "text", true), new("port", "connectors.field.port", "number", true), new("username", "connectors.field.username", "text", true),
        new("fingerprint", "connectors.field.fingerprint", "text", true), new("auth", "connectors.field.auth", "choice", true), new("credential", "connectors.field.credential", "secret", true),
    ]);

    public async Task<IReadOnlyList<ConnectorInstance>> InstancesAsync(CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var last = (await ApiClientService.ReadAsync(c, null, "select connector_id, max(last_run_at) from itg.file_exchanges where connector_id is not null group by connector_id",
            r => (Id: r.GetGuid(0), At: r.IsDBNull(1) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(1)), cancellationToken).ConfigureAwait(false)).ToDictionary(x => x.Id, x => x.At);
        return [.. (await SftpServers.ListAsync(c, null, cancellationToken).ConfigureAwait(false)).Select(s => new ConnectorInstance(s.Id, s.Name, s is { SetByOperator: false, Status: "active" } ? "error" : s.Status,
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["host"] = s.Host, ["port"] = s.Port?.ToString(CultureInfo.InvariantCulture), ["username"] = s.Username, ["fingerprint"] = s.Fingerprint, ["auth"] = s.Auth },
            s.HasCredential, last.GetValueOrDefault(s.Id)))];
    }

    public async Task<ConnectorCheckResult> CheckAsync(Guid? instanceId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        try
        {
            await using var folder = await folders.OpenAsync(c, "sftp", instanceId, string.Empty, cancellationToken).ConfigureAwait(false);
            await folder.ListAsync(cancellationToken).ConfigureAwait(false);
            return new(ConnectorOutcomes.Ok);
        }
        catch (FileExchangeFaultException e)
        {
            return e.ErrorKey switch
            {
                FileExchangeFaultException.ServerNotSet => new(ConnectorOutcomes.NotConfigured, e.ErrorKey),
                FileExchangeFaultException.ServerPaused => new(ConnectorOutcomes.Paused, e.ErrorKey),
                FileExchangeFaultException.BlockedInCopy => new(ConnectorOutcomes.Blocked, e.ErrorKey),
                _ => new(ConnectorOutcomes.Failed, e.ErrorKey),
            };
        }
    }
}

/// <summary>The accounting export (S1.45): a file a person downloads, so there is no outside system to check.</summary>
internal sealed class AccountingExportConnector(ITenantConnectionProvider tenant) : IConnectorProvider
{
    public ConnectorDescription Description { get; } = new("accounting_export", "accounting_export", "screen", "/payroll/journals", false, []);

    public async Task<IReadOnlyList<ConnectorInstance>> InstancesAsync(CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var last = await IdentityDb.ScalarAsync<DateTime?>(c, null, "select max(created_at) from itg.journal_exports", cancellationToken).ConfigureAwait(false);
        return [new ConnectorInstance(null, null, "active", new Dictionary<string, string?>(), null, MailConnector.Utc(last))];
    }

    public Task<ConnectorCheckResult> CheckAsync(Guid? instanceId, CancellationToken cancellationToken) => Task.FromResult(new ConnectorCheckResult(ConnectorOutcomes.NotConfigured));
}

public static class ConnectorRegistration
{
    public static IServiceCollection AddKernelConnectors(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IConnectorProvider, MailConnector>();
        services.AddScoped<IConnectorProvider, PushConnector>();
        services.AddScoped<IConnectorProvider, SftpConnector>();
        services.AddScoped<IConnectorProvider, AccountingExportConnector>();
        services.AddSingleton<IMailServerCheck, SmtpServerCheck>();
        services.AddScoped<IConnectorManager, ConnectorManager>();
        return services;
    }
}
