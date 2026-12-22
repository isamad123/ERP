using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Itg;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg.Portable;

/// <summary>Services of the portable export (S1.74b2, FR-ADM-DAT-09), registered by both hosts: the service and the second person's handler (the job is registered with the kernel jobs).</summary>
public static class PortableExportRegistration
{
    public static IServiceCollection AddKernelPortableExport(this IServiceCollection services)
    {
        services.AddScoped<IPortableExportService, PortableExportService>();
        services.AddSingleton(PortableExportMasking.Load(typeof(PortableExportRegistration).Assembly, "Erp.Kernel.Infrastructure.Access.masking-profile.json"));
        services.AddScoped<IHeldChangeHandler, PortableExportHandler>();
        return services;
    }
}

/// <summary>Destroys the parts of portable exports past their keeping date (run by the export expiry job).</summary>
internal static class PortableExportExpiry
{
    /// <summary>Destroys every stored part of one export, whether or not the row names it (a stopped run names none).</summary>
    public static async Task<bool> PurgeFilesAsync(NpgsqlConnection c, ExportFiles files, Guid exportId, Guid system, CancellationToken ct)
    {
        var stored = await Access.ApiClientService.ReadAsync(c, null, "select id from doc.files where owner_type = $1 and owner_id = $2 and storage_key <> $3",
            r => r.GetGuid(0), ct, PortableExportCodes.OwnerType, exportId, Erp.Kernel.Contracts.Documents.FileStatuses.PurgedKey).ConfigureAwait(false);
        var all = true;
        foreach (var file in stored)
        {
            all &= await files.PurgeAsync(file, system, ct).ConfigureAwait(false);
        }

        return all;
    }

    public static async Task<int> RunAsync(NpgsqlConnection c, ExportFiles files, DateTimeOffset now, int keepDays, Guid system, CancellationToken ct)
    {
        // A run that stopped without a trace, and an approval nobody used within the keeping days.
        await IdentityDb.ExecuteAsync(c, null, "update itg.portable_exports set status = 'failed', error_key = 'errors.portable_export.failed', parts = null, updated_at = $1, updated_by = $2, row_version = row_version + 1 where status in ('queued', 'running') and updated_at <= $3",
            ct, now, system, now.AddHours(-5)).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, null, "update itg.portable_exports set status = 'expired', updated_at = $1, updated_by = $2, row_version = row_version + 1 where status = 'approved' and created_at <= $3",
            ct, now, system, now.AddDays(-keepDays)).ConfigureAwait(false);

        // Files of failed runs, and of done exports past their keeping date. A file on legal hold keeps its row until it is gone.
        var due = await Access.ApiClientService.ReadAsync(c, null, """
            select e.id, e.status from itg.portable_exports e
            where (e.status = 'done' and e.expires_at <= $1)
               or (e.status = 'failed' and exists (select 1 from doc.files f where f.owner_type = $2 and f.owner_id = e.id and f.storage_key <> $3))
            order by e.created_at limit 50
            """, r => (Id: r.GetGuid(0), Status: r.GetString(1)), ct, now, PortableExportCodes.OwnerType, Erp.Kernel.Contracts.Documents.FileStatuses.PurgedKey).ConfigureAwait(false);
        var expired = 0;
        foreach (var item in due)
        {
            if (await PurgeFilesAsync(c, files, item.Id, system, ct).ConfigureAwait(false) && item.Status == "done")
            {
                expired += await IdentityDb.ExecuteAsync(c, null, "update itg.portable_exports set status = 'expired', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status = 'done'", ct, item.Id, now, system)
                    .ConfigureAwait(false);
            }
        }

        return expired;
    }
}
