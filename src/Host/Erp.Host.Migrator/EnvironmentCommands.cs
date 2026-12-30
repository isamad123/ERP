using System.Globalization;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Domain.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane;
using Erp.Kernel.Infrastructure.ControlPlane.Backup;
using Erp.Kernel.Infrastructure.ControlPlane.Environments;
using Erp.Kernel.Infrastructure.ControlPlane.Migration;
using Erp.Kernel.Infrastructure.ControlPlane.Platform;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Documents;
using Erp.Kernel.Infrastructure.Generated;

namespace Erp.Host.Migrator;

/// <summary>
/// The migrator's environment commands (slice S1.63b, Build item 6): the same <see cref="EnvironmentService"/> as the console, in the foreground. Backups go to
/// <c>--backup-folder</c> or <c>ERP_BACKUP_FOLDER</c> with the key of <c>ERP_BACKUP_KEY</c>; the copy's placeholder files to the file store of
/// <c>Files__Store</c>/<c>Files__Root</c> (the API host's settings as environment variables). Operator output, not end-user UI, so it is not localized.
/// </summary>
internal static class EnvironmentCommands
{
    public static async Task<int> RunAsync(string command, TextWriter output, Func<string, string> option, Func<string, string?> optional, ControlPlaneOptions controlPlane,
        ISecretStore secrets, IClock clock, MigrationSet migrations, Func<string, string, CancellationToken, Task<PlatformActor>> authorize, CancellationToken ct)
    {
        var folder = optional("backup-folder") ?? Environment.GetEnvironmentVariable("ERP_BACKUP_FOLDER");
        var key = Environment.GetEnvironmentVariable("ERP_BACKUP_KEY") is { Length: > 0 } k ? BackupCipher.KeyFromSetting(k) : null;
        var (store, _, s3) = DocumentRegistration.HostSettings(name => Environment.GetEnvironmentVariable(name.Replace(":", "__", StringComparison.Ordinal)));
        IFileStore? files = store.Store == "local" && store.Root is null ? null : DocumentRegistration.CreateStore(store, s3, secrets);
        var service = new EnvironmentService(controlPlane, secrets, clock, migrations, [.. KernelAuditCatalog.All, .. HrmAuditCatalog.All], files, folder, key, Environment.GetEnvironmentVariable("ERP_PG_BIN"));
        if (files is null && command != "tenant environment list")
        {
            throw new ArgumentException("Files__Store and Files__Root (or the S3 settings) name the file store of the copies and are not set here; nothing was done. They are in migrator.env "
                + "(docs/runbooks/environments.md); the console does the same work with the API host's settings.");
        }

        switch (command)
        {
            case "tenant environment create":
                {
                    var actor = await authorize(PlatformPermissions.EnvironmentsManage, command, ct).ConfigureAwait(false);
                    var request = new EnvironmentRequest(option("code"), option("kind"), List(optional("hosts")), option("admin-email"), List(optional("allow")),
                        optional("days") is { } days ? int.Parse(days, NumberStyles.None, CultureInfo.InvariantCulture) : null);
                    var result = await service.CreateAsync(actor, request, new Progress(output), ct).ConfigureAwait(false);
                    await output.WriteLineAsync($"{result.Code}: masked copy of production as of {result.SourceTakenAt:u} in {result.DatabaseName}, host {string.Join(", ", result.Hosts)}; "
                        + $"{result.Report.Tables.Count} table(s) changed, {result.Report.FilesReplaced} file(s) replaced, {result.Report.SampledValues} originals sampled, {result.Report.TablesScanned} table(s) scanned, none found. "
                        + $"Send the administrator's invitation with: tenant admin-activation-link --code {result.Code}").ConfigureAwait(false);
                    return 0;
                }

            case "tenant environment retire":
                {
                    var actor = await authorize(PlatformPermissions.EnvironmentsManage, command, ct).ConfigureAwait(false);
                    await service.RetireAsync(actor, option("code"), option("reason"), ct).ConfigureAwait(false);
                    await output.WriteLineAsync($"{option("code")}: retired; its host names no longer answer, and its database, files and secrets were removed").ConfigureAwait(false);
                    return 0;
                }

            case "tenant environment expire":
                {
                    _ = await authorize(PlatformPermissions.EnvironmentsManage, command, ct).ConfigureAwait(false);
                    var retired = await service.ExpireAsync(ct).ConfigureAwait(false);
                    await output.WriteLineAsync(retired.Count == 0 ? "no sandbox is past its date" : "retired: " + string.Join(", ", retired)).ConfigureAwait(false);
                    return 0;
                }

            case "tenant environment list":
                {
                    await output.WriteLineAsync("code\tenvironment\tstatus\tdatabase\thosts\tcopied\tmasked\tprofiles\texpires").ConfigureAwait(false);
                    foreach (var r in await service.ListAsync(optional("code"), ct).ConfigureAwait(false))
                    {
                        await output.WriteLineAsync(string.Join('\t', r.Code, r.EnvType, r.Status, r.DatabaseName, string.Join(',', r.Hosts), Time(r.SourceTakenAt), Time(r.MaskedAt), r.ProfileVersions ?? "-", Time(r.ExpiresAt))).ConfigureAwait(false);
                    }

                    return 0;
                }

            default:
                throw new ArgumentException($"Unknown command '{command}'.");
        }
    }

    private static string Time(DateTimeOffset? at) => at?.ToString("u", CultureInfo.InvariantCulture) ?? "-";

    private static List<string> List(string? value) => value is null ? [] : [.. value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private sealed class Progress(TextWriter output) : IProvisioningProgress
    {
        public async ValueTask StepCompletedAsync(string stepName, CancellationToken cancellationToken) =>
            await output.WriteLineAsync("  " + stepName + " done").ConfigureAwait(false);
    }
}
