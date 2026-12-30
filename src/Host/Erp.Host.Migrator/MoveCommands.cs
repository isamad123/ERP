using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Tenancy;

namespace Erp.Host.Migrator;

/// <summary>
/// Moving a customer to another cluster or region (S1.74a-r1, FR-KRN-TEN-06, R-1252): <c>tenant move-request --tenant --cluster --reason</c> [as] asks;
/// another platform admin approves in the console's requests; <c>tenant move --tenant --cluster</c> [as] carries it out here (backup folder from
/// <c>ERP_BACKUP_FOLDER</c>, key from <c>ERP_BACKUP_KEY</c>, tools from <c>ERP_PG_BIN</c>). <c>cluster status --name --status</c> [as] marks a server.
/// </summary>
internal static class MoveCommands
{
    public static async Task<int> RunAsync(string command, TextWriter output, Func<string, string> option, Func<string, string?> optionalOption, ControlPlaneOptions controlPlane,
        ISecretStore secrets, IClock clock, Func<string, string, CancellationToken, Task<PlatformActor>> authorize, CancellationToken ct)
    {
        var moves = new TenantMoves(controlPlane, secrets, clock);
        switch (command)
        {
            case "tenant move-request":
            {
                var id = await moves.AskAsync(await authorize(PlatformPermissions.TenantsLifecycle, command, ct).ConfigureAwait(false), option("tenant"), option("cluster"), option("reason"), ct).ConfigureAwait(false);
                await output.WriteLineAsync($"move of {option("tenant")} to {option("cluster")}: asked (request {id}); another platform admin approves it in the console, then run tenant move").ConfigureAwait(false);
                return 0;
            }

            case "tenant move":
            {
                var actor = await authorize(PlatformPermissions.TenantsLifecycle, command, ct).ConfigureAwait(false);
                var folder = optionalOption("backup-folder") ?? Environment.GetEnvironmentVariable("ERP_BACKUP_FOLDER") ?? throw new InvalidOperationException("ERP_BACKUP_FOLDER (or --backup-folder) must be set.");
                var key = BackupCipher.KeyFromSetting(Environment.GetEnvironmentVariable("ERP_BACKUP_KEY") ?? throw new InvalidOperationException("ERP_BACKUP_KEY must be set."));
                var outcome = await moves.MoveAsync(actor, option("tenant"), option("cluster"), folder, key, Environment.GetEnvironmentVariable("ERP_PG_BIN"), ct).ConfigureAwait(false);
                if (outcome.Switched)
                {
                    await output.WriteLineAsync($"{option("tenant")}: moved to {option("cluster")}, {outcome.TablesCompared} tables verified; the source database is kept for you to drop (tenant move-list names it)").ConfigureAwait(false);
                    return 0;
                }

                await output.WriteLineAsync($"{option("tenant")}: NOT moved ({outcome.FailureCode}); nothing was switched and the source serves again"
                    + (outcome.Differences.Count > 0 ? $"; tables that differ: {string.Join(", ", outcome.Differences.Take(10))}" : string.Empty)).ConfigureAwait(false);
                return 3;
            }

            case "tenant move-abort":
            {
                // Review S1.74a2 M3 (R-1388): recovers a move whose process was killed (Ctrl+C, lost session, crash).
                var outcome = await moves.AbortAsync(await authorize(PlatformPermissions.TenantsLifecycle, command, ct).ConfigureAwait(false), option("tenant"), option("reason"), ct).ConfigureAwait(false);
                await output.WriteLineAsync(outcome.WasSwitched
                    ? $"{option("tenant")}: the move had switched before it stopped; recorded as moved (the source database is kept for you to drop)"
                    : $"{option("tenant")}: move ended as interrupted; the source serves again{(outcome.TargetDropped ? " and the copy on the target was dropped" : outcome.CopyLeft is { } left ? $"; the target could not be reached, so drop the copy there by hand ({left})" : string.Empty)}; the approved request can be run again within its 7 days").ConfigureAwait(false);
                return 0;
            }

            case "tenant move-list":
                foreach (var m in await moves.ListAsync(option("tenant"), ct).ConfigureAwait(false))
                {
                    await output.WriteLineAsync($"{m.StartedAt:yyyy-MM-dd HH:mm}Z {m.Status}{(m.FailureCode is { } f ? " (" + f + ")" : string.Empty)}: {m.FromCluster}/{m.FromDatabase} ({m.FromRegion}) -> {m.ToCluster}/{(m.ToDatabase.Length == 0 ? "no copy yet" : m.ToDatabase)} ({m.ToRegion})").ConfigureAwait(false);
                }

                return 0;

            case "cluster status":
                await moves.SetClusterStatusAsync(await authorize(PlatformPermissions.TenantsProvision, command, ct).ConfigureAwait(false), option("name"), option("status"), ct).ConfigureAwait(false);
                await output.WriteLineAsync($"cluster {option("name")}: {option("status")}").ConfigureAwait(false);
                return 0;

            default:
                throw new ArgumentException($"Unknown command '{command}'.");
        }
    }
}
