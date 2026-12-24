using Erp.Kernel.Application.Sync;
using Erp.Kernel.Contracts.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Kernel.Infrastructure.Sync;

/// <summary>
/// Registers the mobile sync machinery (slice S1.61b): the receipt filter and the commands' receipts, the delta sync, chunked uploads, push tokens, sync health and the
/// phone rate limits, and the kernel's own mobile manifest. Both hosts call it (the worker sends push and runs the purge and expiry jobs; the API serves the rest).
/// A module adds its manifest with <see cref="AddMobileManifest"/> and its sync entities as <c>IMobileSyncSource</c>.
/// </summary>
public static class SyncRegistration
{
    public static IServiceCollection AddKernelSync(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<AccessAsOf>();
        services.TryAddScoped<CurrentClientAction>();
        services.TryAddScoped<ICurrentClientAction>(sp => sp.GetRequiredService<CurrentClientAction>());
        services.TryAddScoped<IClientActions, ClientActions>();
        services.TryAddScoped<IClientActionGate, ClientActionGate>();
        services.TryAddSingleton<MobileCommandCatalog>();
        services.AddMobileManifest("kernel", Embedded("Erp.Kernel.Infrastructure.Access.mobile-commands.json"));
        services.TryAddScoped<ISyncService, SyncService>();
        services.TryAddScoped<IUploadService, UploadService>();
        services.TryAddScoped<IPushTokenService, PushTokenService>();
        services.TryAddScoped<ISyncHealth, SyncHealthService>();
        services.TryAddScoped<Erp.Kernel.Contracts.Sync.IMobileAdminReports, MobileAdminReportService>(); // S1.69d: the administrators' reports of 13A.3
        services.TryAddSingleton<MobileRateCounters>();
        services.TryAddScoped<IMobileRateLimiter, MobileRateLimiter>();
        services.TryAddSingleton<IPhoneWriteLanes, PhoneWriteLanes>(); // S1.76c (R-1812): a burst of phones never takes the customer's whole pool
        return services;
    }

    /// <summary>
    /// The push provider adapter of this host, chosen by configuration and never hard-coded (S1.61b Build item 11; S1.77a, R-777): <c>Push:Provider</c> =
    /// <c>fcm</c> registers the Firebase Cloud Messaging adapter with the <c>Push:Fcm:*</c> settings (<see cref="Notifications.Push.FcmOptions"/>, all required,
    /// no defaults; the key itself only in the secret store). Without a provider no token is accepted and nothing is sent. Both hosts call it (the API
    /// accepts tokens of the provider; the worker sends).
    /// </summary>
    public static IServiceCollection AddPushProviders(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config, Erp.BuildingBlocks.Application.Tenancy.ISecretStore secrets)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);
        var provider = config["Push:Provider"]?.Trim();
        if (string.IsNullOrEmpty(provider))
        {
            return services;
        }

        if (provider == Notifications.Push.Relay.PushRelayClientOptions.ProviderCode)
        {
            return AddRelayPushProvider(services, config, secrets);
        }

        if (provider != Notifications.Push.FcmPushProvider.ProviderCode)
        {
            throw new InvalidOperationException($"Push:Provider names an adapter this host does not have: {provider} (docs/runbooks/mobile-api.md).");
        }

        var fcm = Notifications.Push.FcmOptions.From(config)
            ?? throw new InvalidOperationException("Push:Provider is fcm but a Push:Fcm setting is missing or not an https address: ProjectId, CredentialRef, TokenEndpoint, ApiBaseAddress, Scope (docs/runbooks/mobile-api.md).");
        services.AddSingleton<IPushProvider>(sp => new Notifications.Push.FcmPushProvider(fcm, secrets, sp.GetRequiredService<Erp.BuildingBlocks.Domain.Time.IClock>()));
        return services;
    }

    /// <summary>
    /// <c>Push:Provider</c> = <c>relay</c> (S1.77b, R-1090): an on-premises installation sends push through the vendor's relay. <c>Push:Relay:BaseAddress</c> and
    /// <c>Push:Relay:KeyRef</c> are required and have no default; the installation's signing key lives only in the secret store (docs/runbooks/push-relay.md).
    /// The adapter's code is <c>fcm</c> (the tokens are FCM tokens), so a host never registers both.
    /// </summary>
    private static IServiceCollection AddRelayPushProvider(IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration config, Erp.BuildingBlocks.Application.Tenancy.ISecretStore secrets)
    {
        var relay = Notifications.Push.Relay.PushRelayClientOptions.From(config)
            ?? throw new InvalidOperationException("Push:Provider is relay but Push:Relay:BaseAddress (an https address with no path) or Push:Relay:KeyRef is missing (docs/runbooks/push-relay.md).");
        services.TryAddSingleton<Erp.BuildingBlocks.Infrastructure.Resilience.ConnectorBreakers>();
        services.AddSingleton(relay);
        services.AddSingleton(new Notifications.Push.Relay.InstallationKeyStore(relay, secrets));
        services.AddSingleton<IPushProvider>(sp => new Notifications.Push.Relay.RelayPushProvider(relay, sp.GetRequiredService<Notifications.Push.Relay.InstallationKeyStore>(),
            sp.GetRequiredService<Erp.BuildingBlocks.Domain.Time.IClock>(), sp.GetRequiredService<Erp.BuildingBlocks.Infrastructure.Resilience.ConnectorBreakers>()));
        services.AddSingleton(sp => new Notifications.Push.Relay.PushRelayRegistrar(relay, sp.GetRequiredService<Notifications.Push.Relay.InstallationKeyStore>(),
            sp.GetRequiredService<Erp.BuildingBlocks.Domain.Time.IClock>()));
        services.AddSingleton<Notifications.Push.Relay.IPushRelayClient>(sp => sp.GetRequiredService<Notifications.Push.Relay.PushRelayRegistrar>());
        return services;
    }

    /// <summary>Adds a module's mobile manifest (<c>Access/mobile-commands.json</c>); every manifest is checked when the catalogue is first built.</summary>
    public static IServiceCollection AddMobileManifest(this IServiceCollection services, string module, string json)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (!services.Any(d => d.ServiceType == typeof(MobileManifestSource) && d.ImplementationInstance is MobileManifestSource m && m.Module == module))
        {
            services.AddSingleton(new MobileManifestSource(module, json));
        }

        return services;
    }

    private static string Embedded(string name)
    {
        using var stream = typeof(SyncRegistration).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"Embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
