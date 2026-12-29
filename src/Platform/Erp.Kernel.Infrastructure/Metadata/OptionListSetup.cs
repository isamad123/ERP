using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Metadata;

/// <summary>One item of a system option list a module ships (CR-122).</summary>
public sealed record OptionItemSeed(string Code, string LabelEn, string? LabelUr, int Seq, JsonObject Attributes);

/// <summary>What bringing shipped data up to date did (G9, R-3308).</summary>
/// <param name="Created">Rows written for the first time.</param>
/// <param name="Updated">Shipped rows nobody had changed, brought up to date.</param>
/// <param name="Kept">Rows the customer changed that lack something the product now ships: which, and what, for its administrator.</param>
public sealed record ShippedSetupResult(int Created, int Updated, IReadOnlyList<string> Kept);

/// <summary>A system option list a module ships: its code, names and items.</summary>
public sealed record OptionListSeed(string Code, string NameEn, string? NameUr, IReadOnlyList<OptionItemSeed> Items);

/// <summary>
/// Option list set-up of a customer database (CR-122, first used by the HR document types, slice S1.24 ruling Q2), run by provisioning, by the migrator's
/// <c>migrate</c> and when a licence adds modules, next to the other set-ups: every list of a module's <c>option-lists.json</c> exists as a system
/// list and every shipped item exists, keyed by list and item code. A customer's edit of an item (label, attributes, active flag) is never overwritten;
/// an item the customer added is never touched; a later product item is added, and an item nobody changed since the product wrote it gets the attributes a later release adds to it
/// (G9, CR-235, R-3308; one that is there is never replaced). An item the customer changed that lacks one is named for its administrator. Shipped items carry the attribute <c>system</c> (they cannot be switched off).
/// Baseline data, not change-logged.
/// </summary>
public static class OptionListSetup
{
    public const string FileName = "option-lists.json";

    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip };

    public static IReadOnlyList<OptionListSeed> Parse(string json)
    {
        var root = JsonNode.Parse(json, null, Options) as JsonObject ?? throw new InvalidDataException("the option list manifest is not an object");
        var lists = new List<OptionListSeed>();
        foreach (var list in root["lists"]?.AsArray() ?? [])
        {
            var name = list!["name"]!;
            var items = new List<OptionItemSeed>();
            var seq = 10;
            foreach (var item in list["items"]!.AsArray())
            {
                var label = item!["label"]!;
                var attributes = item["attributes"]?.AsObject() is { } a ? JsonNode.Parse(a.ToJsonString())!.AsObject() : [];
                attributes["system"] = true;
                items.Add(new OptionItemSeed(item["code"]!.GetValue<string>(), label["en"]!.GetValue<string>(), label["ur"]?.GetValue<string>(), seq, attributes));
                seq += 10;
            }

            lists.Add(new OptionListSeed(list["code"]!.GetValue<string>(), name["en"]!.GetValue<string>(), name["ur"]?.GetValue<string>(), items));
        }

        return lists;
    }

    public static IReadOnlyList<OptionListSeed> FromFolders(IEnumerable<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var all = new List<OptionListSeed>();
        foreach (var folder in folders)
        {
            var path = Path.Combine(folder, FileName);
            if (File.Exists(path))
            {
                all.AddRange(Parse(File.ReadAllText(path)));
            }
        }

        return all;
    }

    /// <returns>What was written, and the changed items that lack an attribute.</returns>
    public static Task<ShippedSetupResult> EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyList<string> manifestFolders, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifestFolders);
        return EnsureAsync(connection, transaction, FromFolders(manifestFolders), now, cancellationToken);
    }

    /// <returns>What was written, and the changed items that lack an attribute.</returns>
    public static async Task<ShippedSetupResult> EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IEnumerable<OptionListSeed> lists, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lists);
        var own = transaction is null;
        var tx = transaction ?? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await IdentityDb.ExecuteAsync(connection, tx, "select pg_advisory_xact_lock(hashtext('cfg.option_list_setup'))", cancellationToken).ConfigureAwait(false);
            var system = BaselineSeed.SystemUserId;
            var (changed, updated) = (0, 0);
            var kept = new List<string>();
            foreach (var list in lists.OrderBy(l => l.Code, StringComparer.Ordinal))
            {
                var names = new JsonObject { ["en"] = list.NameEn };
                if (list.NameUr is { } nameUr)
                {
                    names["ur"] = nameUr;
                }

                changed += await IdentityDb.ExecuteAsync(connection, tx, """
                    insert into cfg.option_lists (id, code, name_i18n, is_system, is_active, created_at, created_by, updated_at, updated_by, row_version)
                    values ($1, $2, $3::jsonb, true, true, $4, $5, $4, $5, 1)
                    on conflict (lower(code)) do nothing
                    """, cancellationToken, Guid.CreateVersion7(now), list.Code, names.ToJsonString(), now, system).ConfigureAwait(false);
                var listId = await IdentityDb.ScalarAsync<Guid>(connection, tx, "select id from cfg.option_lists where lower(code) = lower($1)", cancellationToken, list.Code).ConfigureAwait(false);
                foreach (var item in list.Items)
                {
                    var label = new JsonObject { ["en"] = item.LabelEn };
                    if (item.LabelUr is { } labelUr)
                    {
                        label["ur"] = labelUr;
                    }

                    var attributes = item.Attributes.ToJsonString();
                    var added = await IdentityDb.ExecuteAsync(connection, tx, """
                        insert into cfg.option_list_items (id, list_id, code, label_i18n, seq, is_active, attributes, created_at, created_by, updated_at, updated_by, row_version)
                        values ($1, $2, $3, $4::jsonb, $5, true, $6::jsonb, $7, $8, $7, $8, 1)
                        on conflict (list_id, lower(code)) do nothing
                        """, cancellationToken, Guid.CreateVersion7(now), listId, item.Code, label.ToJsonString(), item.Seq, attributes, now, system).ConfigureAwait(false);
                    changed += added;
                    if (added > 0)
                    {
                        continue;
                    }

                    // What the row says itself stands: only what it lacks is added.
                    updated += await IdentityDb.ExecuteAsync(connection, tx, """
                        update cfg.option_list_items set attributes = $3::jsonb || coalesce(attributes, '{}'::jsonb), updated_at = $4, row_version = row_version + 1
                        where list_id = $1 and lower(code) = lower($2) and created_by = $5 and updated_by = $5 and not coalesce(attributes, '{}'::jsonb) ?& array(select jsonb_object_keys($3::jsonb))
                        """, cancellationToken, listId, item.Code, attributes, now, system).ConfigureAwait(false);
                    var lacks = await IdentityDb.ScalarAsync<string>(connection, tx, """
                        select string_agg(k, ', ' order by k) from cfg.option_list_items i, jsonb_object_keys($3::jsonb) k
                        where i.list_id = $1 and lower(i.code) = lower($2) and not coalesce(i.attributes, '{}'::jsonb) ? k
                        """, cancellationToken, listId, item.Code, attributes).ConfigureAwait(false);
                    if (lacks is not null)
                    {
                        kept.Add($"{list.Code} {item.Code}: {lacks}");
                    }
                }
            }

            if (own)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return new ShippedSetupResult(changed, updated, kept);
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
