using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Documents.Templates;

/// <summary>One product template a module ships (a sample letter of S1.24b): the template for all companies and its first, active version.</summary>
public sealed record TemplateSeed(string Code, string Kind, string EntityType, string Language, JsonObject Name, string OutputFormat, string Body)
{
    /// <summary>The SHA-256 of the texts this template was shipped with before (G23, R-3631): a customer who still uses one of them, unchanged, gets the present text as the next version.</summary>
    public IReadOnlyList<string> Replaces { get; init; } = [];
}

/// <summary>
/// Template set-up of a customer database (slice S1.24b, CR-080 detail, ruling Q10), run by provisioning, by the migrator's <c>migrate</c> and when a licence adds
/// modules, next to the other set-ups: every template of a module's <c>templates.json</c> exists for all companies with an active first version, keyed by code and
/// language. A template that exists (changed or retired by the customer, or the customer's own of that code) is never touched; one whose version in use is an earlier shipped text named in
/// <c>replaces</c> gets the present text as its next version (G23, R-3631). Baseline data, not change-logged.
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
            JsonNode.Parse(t["name"]!.ToJsonString())!.AsObject(), t["outputFormat"]!.GetValue<string>(), t["body"]!.GetValue<string>())
        {
            Replaces = [.. (t["replaces"]?.AsArray() ?? []).Select(h => h!.GetValue<string>())],
        })];
    }

    /// <returns>The number of templates created.</returns>
    public static async Task<int> EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyList<string> manifestFolders, DateTimeOffset now, CancellationToken cancellationToken)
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
            var created = 0;
            foreach (var seed in seeds)
            {
                var exists = await IdentityDb.ScalarAsync<long>(connection, tx, "select count(*) from doc.templates where lower(code) = lower($1) and language = $2 and company_id is null", cancellationToken, seed.Code, seed.Language).ConfigureAwait(false);
                if (exists > 0)
                {
                    await RepairAsync(connection, tx, seed, now, cancellationToken).ConfigureAwait(false);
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

            return created;
        }
        finally
        {
            if (own)
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Brings a shipped template up to its present text where the customer still uses an earlier shipped one: the version in use was written by the set-up and its text is one of
    /// <see cref="TemplateSeed.Replaces"/>. The earlier version stays, retired; a draft a customer began is not touched.
    /// </summary>
    private static async Task RepairAsync(NpgsqlConnection connection, NpgsqlTransaction tx, TemplateSeed seed, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (seed.Replaces.Count == 0)
        {
            return;
        }

        var system = BaselineSeed.SystemUserId;
        var template = await IdentityDb.ScalarAsync<Guid?>(connection, tx, """
            select t.id from doc.templates t join doc.template_versions v on v.id = t.active_version_id
            where lower(t.code) = lower($1) and t.language = $2 and t.company_id is null and t.source = 'pack' and t.is_active and v.created_by = $3 and v.status = 'active'
              and encode(sha256(convert_to(v.body, 'UTF8')), 'hex') = any($4)
            """, cancellationToken, seed.Code, seed.Language, system, seed.Replaces.ToArray()).ConfigureAwait(false);
        if (template is not { } id)
        {
            return;
        }

        var version = Guid.CreateVersion7(now);
        await IdentityDb.ExecuteAsync(connection, tx, "update doc.template_versions set status = 'retired', updated_at = $2, updated_by = $3, row_version = row_version + 1 where template_id = $1 and status = 'active'", cancellationToken, id, now, system).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(connection, tx, """
            insert into doc.template_versions (id, template_id, version, body, output_format, status, created_at, created_by, updated_at, updated_by, row_version)
            select $1, $2, max(v.version) + 1, $3, $4, 'active', $5, $6, $5, $6, 1 from doc.template_versions v where v.template_id = $2
            """, cancellationToken, version, id, seed.Body, seed.OutputFormat, now, system).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(connection, tx, "update doc.templates set active_version_id = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", cancellationToken, id, version, now, system).ConfigureAwait(false);
    }
}
