using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Application.Itg;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Itg;

/// <summary>What <see cref="ImportSetup"/> did.</summary>
/// <param name="Created">Shipped templates written.</param>
/// <param name="Updated">Shipped templates nobody had changed, brought up to date.</param>
/// <param name="LeavingOut">Shipped templates the customer changed that do not read every column of their type: code and columns, for its administrator.</param>
public sealed record ImportSetupResult(int Created, int Updated, IReadOnlyList<string> LeavingOut);

/// <summary>
/// Import set-up of a customer database (slice S1.16a, FR-ADM-INT-04), run by provisioning, by <c>migrate</c> and when a licence
/// adds modules: every import type of the installed modules gets its shipped template (<c>default.&lt;type&gt;</c>, version 1), keyed
/// by code. A shipped template nobody changed is brought up to the present columns of its type (review S1.87 M2: a new column was dropped from the files of every earlier customer); one a customer changed
/// (version above 1 or edited by someone else) is never overwritten, and is named while it leaves out a column. Batches keep the mapping they were uploaded with.
/// </summary>
public static class ImportSetup
{
    public const string DefaultPrefix = "default.";

    public static Task<ImportSetupResult> EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyList<string> manifestFolders, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifestFolders);
        var types = ImportManifest.Parse(ImportManifest.KernelJson).Concat(ImportManifest.FromFolders(manifestFolders)).GroupBy(t => t.Code, StringComparer.Ordinal).Select(g => g.Last()).ToList();
        return EnsureAsync(connection, transaction, types, now, cancellationToken);
    }

    public static async Task<ImportSetupResult> EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IEnumerable<ImportTypeDefinition> types, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(types);
        var own = transaction is null;
        var tx = transaction ?? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await IdentityDb.ExecuteAsync(connection, tx, "select pg_advisory_xact_lock(hashtext('itg.import_setup'))", cancellationToken).ConfigureAwait(false);
            var (created, updated) = (0, 0);
            var leavingOut = new List<string>();
            foreach (var type in types.OrderBy(t => t.Code, StringComparer.Ordinal))
            {
                // The type's own name: the screen marks the shipped template with its badge (is_default), so no text is written here (finding 16).
                var name = new JsonObject();
                foreach (var (language, text) in type.Name)
                {
                    name[language] = text;
                }

                var code = DefaultPrefix + type.Code;
                var mapping = new JsonPayload(TemplateMapping.DefaultFor(type).ToJsonString());
                var added = await IdentityDb.ExecuteAsync(connection, tx, """
                    insert into itg.import_templates (id, code, name_i18n, entity_type, format, mapping, version, mode, is_default, is_active,
                        created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3, $4, 'csv', $5, 1, 'create', true, true, $6, $7, $6, $7, 1)
                    on conflict (lower(code)) do nothing
                    """, cancellationToken, Guid.CreateVersion7(now), code, new JsonPayload(name.ToJsonString()), type.Code, mapping, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
                created += added;
                if (added > 0)
                {
                    continue;
                }

                updated += await IdentityDb.ExecuteAsync(connection, tx, """
                    update itg.import_templates set mapping = $2, updated_at = $3, row_version = row_version + 1
                    where lower(code) = lower($1) and is_default and version = 1 and updated_by = $4 and mapping is distinct from $2
                    """, cancellationToken, code, mapping, now, BaselineSeed.SystemUserId).ConfigureAwait(false);
                var stored = await IdentityDb.ScalarAsync<string>(connection, tx, "select mapping::text from itg.import_templates where lower(code) = lower($1)", cancellationToken, code).ConfigureAwait(false);
                using var json = JsonDocument.Parse(stored!);
                var read = TemplateMapping.Parse(json.RootElement);
                if (type.Columns.Where(c => ImportRowPipeline.MappedTo(read, c) is null).Select(c => c.Name).ToList() is { Count: > 0 } left)
                {
                    leavingOut.Add($"{code} does not read {string.Join(", ", left)}");
                }
            }

            if (own)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return new ImportSetupResult(created, updated, leavingOut);
        }
        finally
        {
            if (own)
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
