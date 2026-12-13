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
        services.TryAddSingleton<MobileRateCounters>();
        services.TryAddScoped<IMobileRateLimiter, MobileRateLimiter>();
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
