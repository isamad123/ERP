using System.Globalization;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

namespace Erp.Host.Migrator;

/// <summary>
/// Custom domains of a customer (S1.74a-r1, FR-KRN-TEN-08, R-1254): <c>tenant domain add|verify|make-first|remove --tenant --host</c> [as], <c>tenant domain list --tenant</c>.
/// The check fetches <c>http://&lt;host&gt;/.well-known/erp-domain/&lt;token&gt;</c> without following redirects; the operator points the name at this installation
/// (DNS, proxy and certificate) before asking for it.
/// </summary>
internal static class DomainCommands
{
    public static async Task<int> RunAsync(string command, TextWriter output, Func<string, string> option, ControlPlaneOptions controlPlane, IClock clock,
        Func<string, string, CancellationToken, Task<PlatformActor>> authorize, CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
        var domains = new TenantDomains(controlPlane, clock, async (uri, token) =>
        {
            using var response = await http.GetAsync(uri, token).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(token).ConfigureAwait(false) : null;
        });
        switch (command)
        {
            case "tenant domain add":
            {
                var pending = await domains.AddAsync(await authorize(PlatformPermissions.TenantsLifecycle, command, ct).ConfigureAwait(false), option("tenant"), option("host"), ct).ConfigureAwait(false);
                await output.WriteLineAsync($"{pending.Host}: pending. Point it at this installation, then run tenant domain verify; the check asks {pending.CheckAddress}").ConfigureAwait(false);
                return 0;
            }

            case "tenant domain verify":
            {
                var ok = await domains.VerifyAsync(await authorize(PlatformPermissions.TenantsLifecycle, command, ct).ConfigureAwait(false), option("tenant"), option("host"), ct).ConfigureAwait(false);
                await output.WriteLineAsync(ok ? $"{option("host")}: verified, served from now on" : $"{option("host")}: the check did not answer the token; still pending, not served").ConfigureAwait(false);
                return ok ? 0 : 3;
            }

            case "tenant domain make-first":
            {
                var before = await domains.MakeFirstAsync(await authorize(PlatformPermissions.TenantsLifecycle, command, ct).ConfigureAwait(false), option("tenant"), option("host"), ct).ConfigureAwait(false);
                await output.WriteLineAsync($"{option("host")}: the first address from now on, in e-mails and for the company code; {before} stays served").ConfigureAwait(false);
                return 0;
            }

            case "tenant domain remove":
                await domains.RemoveAsync(await authorize(PlatformPermissions.TenantsLifecycle, command, ct).ConfigureAwait(false), option("tenant"), option("host"), ct).ConfigureAwait(false);
                await output.WriteLineAsync($"{option("host")}: removed, never served again").ConfigureAwait(false);
                return 0;

            case "tenant domain list":
                foreach (var d in await domains.ListAsync(option("tenant"), ct).ConfigureAwait(false))
                {
                    await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                        $"{d.Host}\t{d.State}{(d.IsPrimary ? " (primary)" : string.Empty)}\tadded {d.CreatedAt:yyyy-MM-dd}{(d.VerifiedAt is { } v ? $", verified {v:yyyy-MM-dd}" : string.Empty)}{(d.RemovedAt is { } r ? $", removed {r:yyyy-MM-dd}" : string.Empty)}")).ConfigureAwait(false);
                }

                return 0;

            default:
                throw new ArgumentException($"Unknown command '{command}'.");
        }
    }
}
