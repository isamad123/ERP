using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Jobs;
using Erp.Kernel.Application.ControlPlane.Tenancy;
using Erp.Kernel.Contracts.Releases;
using Npgsql;

namespace Erp.Kernel.Infrastructure.ControlPlane.Releases;

/// <summary>
/// The diagnostic bundle (S1.74b, FR-ADM-PLT-12, R-1514). Parts: <c>versions.json</c> (installed against shipped modules and the pre-check), <c>licence.json</c> (edition,
/// modules, limits and state: no key, no signature, no licence file), <c>health.json</c> (the system health page), <c>job-failures.json</c> (failed runs of the last seven days
/// as a count per job and day: never an error text, which can carry a value), <c>setting-keys.json</c> (the keys that have a value and their layer: never the value) and
/// <c>environment.json</c> (deployment mode, runtime and operating system). <c>manifest.json</c> names each part with its SHA-256. Built from the customer's own database only.
/// </summary>
public sealed class DiagnosticsBundle(ControlPlaneOptions controlPlane, IReleaseVersions versions, ILicenceService licence, ISystemHealth health, ITenantConnectionProvider connections, IClock clock)
    : IDiagnosticsBundle
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public async Task<DiagnosticsFile> BuildAsync(CancellationToken cancellationToken)
    {
        if (controlPlane.DeploymentMode != DeploymentModes.OnPrem)
        {
            throw new DiagnosticsRefusedException("errors.diagnostics.on_premises_only");
        }

        var now = clock.UtcNow;
        var parts = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["versions.json"] = Serialize(await versions.VersionAsync(cancellationToken).ConfigureAwait(false)),
            ["licence.json"] = Serialize(await licence.LicenceAsync(cancellationToken).ConfigureAwait(false)),
            ["health.json"] = Serialize(await health.ReadAsync(cancellationToken).ConfigureAwait(false)),
        };

        var failures = new List<object>();
        var settingKeys = new List<object>();
        await using (var c = (NpgsqlConnection)await connections.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using (var command = new NpgsqlCommand("""
                select d.code, (r.finished_at at time zone 'UTC')::date, count(*)
                from job.runs r join job.definitions d on d.id = r.definition_id
                where r.status = 'failed' and r.finished_at > $1 group by d.code, 2 order by 2 desc, d.code
                """, c) { Parameters = { new NpgsqlParameter { Value = now.AddDays(-7) } } })
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    failures.Add(new { job = reader.GetString(0), day = reader.GetFieldValue<DateOnly>(1), failed = reader.GetInt64(2) });
                }
            }

            await using var keys = new NpgsqlCommand("select setting_key, layer, count(*) from cfg.setting_values group by setting_key, layer order by setting_key, layer", c);
            await using var keyReader = await keys.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await keyReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                settingKeys.Add(new { key = keyReader.GetString(0), layer = keyReader.GetString(1), values = keyReader.GetInt64(2) });
            }
        }

        parts["job-failures.json"] = Serialize(failures);
        parts["setting-keys.json"] = Serialize(settingKeys);
        parts["environment.json"] = Serialize(new
        {
            deployment = controlPlane.DeploymentMode,
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
            processors = Environment.ProcessorCount,
        });
        parts["manifest.json"] = Serialize(new
        {
            format = "erp.diagnostics/1",
            createdAt = now,
            files = parts.Select(p => new { name = p.Key, bytes = p.Value.Length, sha256 = Convert.ToHexStringLower(SHA256.HashData(p.Value)) }).ToList(),
        });

        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in parts)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
                await using var stream = entry.Open();
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
        }

        return new DiagnosticsFile($"diagnostics-{now:yyyyMMdd-HHmm}.zip", output.ToArray());
    }

    private static byte[] Serialize<T>(T value) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Json));
}
