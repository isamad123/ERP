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
        services.AddScoped<IHeldChangeHandler, PortableExportHandler>();
        return services;
    }
}

/// <summary>Destroys the parts of portable exports past their keeping date (run by the export expiry job).</summary>
internal static class PortableExportExpiry
{
    public static async Task<int> RunAsync(NpgsqlConnection c, ExportFiles files, DateTimeOffset now, Guid system, CancellationToken ct)
    {
        var due = await Access.ApiClientService.ReadAsync(c, null, "select id, parts::text from itg.portable_exports where status = 'done' and expires_at <= $1 order by expires_at limit 50",
            r => (Id: r.GetGuid(0), Parts: r.IsDBNull(1) ? "[]" : r.GetString(1)), ct, now).ConfigureAwait(false);
        foreach (var item in due)
        {
            foreach (var part in System.Text.Json.JsonSerializer.Deserialize<List<PortablePart>>(item.Parts)!)
            {
                await files.PurgeAsync(part.FileId, system, ct).ConfigureAwait(false);
            }

            await IdentityDb.ExecuteAsync(c, null, "update itg.portable_exports set status = 'expired', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1 and status = 'done'", ct, item.Id, now, system)
                .ConfigureAwait(false);
        }

        return due.Count;
    }
}
