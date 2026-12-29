using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Notifications;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Documents.Templates;

/// <summary>One product template a module ships (a sample letter of S1.24b): the template for all companies and its first, active version.</summary>
public sealed record TemplateSeed(string Code, string Kind, string EntityType, string Language, JsonObject Name, string OutputFormat, string Body);

/// <summary>
/// Template set-up of a customer database (slice S1.24b, CR-080 detail, ruling Q10), run by provisioning, by the migrator's <c>migrate</c> and when a licence adds
/// modules, next to the other set-ups: every template of a module's <c>templates.json</c> exists for all companies with an active first version, keyed by code and
/// language. A shipped template nobody changed gets the present text as its next version, so a repaired letter reaches every customer (G9, CR-235, R-3308): the earlier version stays, retired, since documents name the
/// version they were made from. One the customer changed (a version of their own, a draft too), retired or made themselves is never touched; it is named while it lacks a field the shipped text prints.
/// Baseline data, not change-logged.
/// </summary>
public static class TemplateSeedSetup
{
    public const string FileName = "templates.json";

    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip };

    public static IReadOnlyList<TemplateSeed> Parse(string json)
    {
        var root = JsonNode.Parse(json, null, Options) as JsonObject ?? throw new InvalidDataException("the template manifest is not an object");
        return [.. (root["templates"]?.AsArray() ?? []).Select(t => new TemplateSeed(
            t!["code"]!.GetValue<string>(), t["kind"]!.GetValue<string>(), t["entityType"]!.GetValue<string>(), t["language"]!.GetValue<string>(),
            JsonNode.Parse(t["name"]!.ToJsonString())!.AsObject(), t["outputFormat"]!.GetValue<string>(), t["body"]!.GetValue<string>()))];
    }

    /// <returns>What was written, and the changed templates that print less than the shipped ones.</returns>
    public static async Task<Metadata.ShippedSetupResult> EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyList<string> manifestFolders, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(manifestFolders);
        var seeds = new List<TemplateSeed>();
        foreach (var folder in manifestFolders)
        {
            var path = Path.Combine(folder, FileName);
            if (File.Exists(path))
            {
                seeds.AddRange(Parse(File.ReadAllText(path)));
            }
        }

        var own = transaction is null;
        var tx = transaction ?? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await IdentityDb.ExecuteAsync(connection, tx, "select pg_advisory_xact_lock(hashtext('doc.template_setup'))", cancellationToken).ConfigureAwait(false);
            var system = BaselineSeed.SystemUserId;
            var (created, updated) = (0, 0);
            var kept = new List<string>();
            foreach (var seed in seeds)
            {
                var rows = await NotificationConsumer.ReadAsync(connection, tx, """
                    select t.id, t.is_active, v.id, v.body, t.source <> 'pack' or t.created_by <> $3 or t.updated_by <> $3
                        or exists (select 1 from doc.template_versions o where o.template_id = t.id and (o.created_by <> $3 or o.updated_by <> $3)),
                        (select max(o.version) from doc.template_versions o where o.template_id = t.id)
                    from doc.templates t left join doc.template_versions v on v.id = t.active_version_id
                    where lower(t.code) = lower($1) and t.language = $2 and t.company_id is null
                    """, r => (Id: r.GetGuid(0), Active: r.GetBoolean(1), Version: r.IsDBNull(2) ? (Guid?)null : r.GetGuid(2), Body: r.IsDBNull(3) ? null : r.GetString(3), Changed: r.GetBoolean(4), Last: r.IsDBNull(5) ? 0 : r.GetInt32(5)),
                    cancellationToken, seed.Code, seed.Language, system).ConfigureAwait(false);
                if (rows.Count > 0)
                {
                    var row = rows[0];
                    if (!row.Active || row.Version is not { } inForce || row.Body == seed.Body)
                    {
                        continue;
                    }

                    if (row.Changed)
                    {
                        var prints = TemplateSandbox.Mentions(row.Body!);
                        if (TemplateSandbox.Mentions(seed.Body).Where(m => m.Contains('.', StringComparison.Ordinal) && !prints.Contains(m)).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } lacks)
                        {
                            kept.Add($"{seed.Code} ({seed.Language}): {string.Join(", ", lacks)}");
                        }

                        continue;
                    }

                    var next = Guid.CreateVersion7(now);
                    await IdentityDb.ExecuteAsync(connection, tx, "update doc.template_versions set status = 'retired', updated_at = $2, row_version = row_version + 1 where id = $1", cancellationToken, inForce, now).ConfigureAwait(false);
                    await IdentityDb.ExecuteAsync(connection, tx, """
                        insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version)
                        values ($1, $2, $3, $4, $5, 'active', $6, $7, $6, $7, 1)
                        """, cancellationToken, next, row.Id, row.Last + 1, seed.Body, seed.OutputFormat, now, system).ConfigureAwait(false);
                    await IdentityDb.ExecuteAsync(connection, tx, "update doc.templates set active_version_id = $2, updated_at = $3, row_version = row_version + 1 where id = $1", cancellationToken, row.Id, next, now).ConfigureAwait(false);
                    updated++;
                    continue;
                }

                var id = Guid.CreateVersion7(now);
                var versionId = Guid.CreateVersion7(now);
                await IdentityDb.ExecuteAsync(connection, tx, """
                    insert into doc.templates (id, code, name_i18n, kind, entity_type, company_id, language, source, active_version_id, is_active, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3::jsonb, $4, $5, null, $6, 'pack', null, true, $7, $8, $7, $8, 1)
                    """, cancellationToken, id, seed.Code, seed.Name.ToJsonString(), seed.Kind, seed.EntityType, seed.Language, now, system).ConfigureAwait(false);
                await IdentityDb.ExecuteAsync(connection, tx, """
                    insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, 1, $3, $4, 'active', $5, $6, $5, $6, 1)
                    """, cancellationToken, versionId, id, seed.Body, seed.OutputFormat, now, system).ConfigureAwait(false);
                await IdentityDb.ExecuteAsync(connection, tx, "update doc.templates set active_version_id = $2 where id = $1", cancellationToken, id, versionId).ConfigureAwait(false);
                created++;
            }

            if (own)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return new Metadata.ShippedSetupResult(created, updated, kept);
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
