using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.Kernel.Infrastructure.ControlPlane.Provisioning;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Metadata;

/// <summary>One item of a system option list a module ships (CR-122).</summary>
public sealed record OptionItemSeed(string Code, string LabelEn, string? LabelUr, int Seq, JsonObject Attributes);

/// <summary>A system option list a module ships: its code, names and items.</summary>
public sealed record OptionListSeed(string Code, string NameEn, string? NameUr, IReadOnlyList<OptionItemSeed> Items);

/// <summary>
/// Option list set-up of a customer database (CR-122, first used by the HR document types, slice S1.24 ruling Q2), run by provisioning, by the migrator's
/// <c>migrate</c> and when a licence adds modules, next to the other set-ups: every list of a module's <c>option-lists.json</c> exists as a system
/// list and every shipped item exists, keyed by list and item code. A customer's edit of an item (label, attributes, active flag) is never overwritten;
/// an item the customer added is never touched; a later product item is added. Shipped items carry the attribute <c>system</c> (they cannot be switched off).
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

    /// <returns>The number of lists and items created.</returns>
    public static Task<int> EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IReadOnlyList<string> manifestFolders, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifestFolders);
        return EnsureAsync(connection, transaction, FromFolders(manifestFolders), now, cancellationToken);
    }

    /// <returns>The number of lists and items created.</returns>
    public static async Task<int> EnsureAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, IEnumerable<OptionListSeed> lists, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lists);
        var own = transaction is null;
        var tx = transaction ?? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await IdentityDb.ExecuteAsync(connection, tx, "select pg_advisory_xact_lock(hashtext('cfg.option_list_setup'))", cancellationToken).ConfigureAwait(false);
            var system = BaselineSeed.SystemUserId;
            var changed = 0;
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

                    changed += await IdentityDb.ExecuteAsync(connection, tx, """
                        insert into cfg.option_list_items (id, list_id, code, label_i18n, seq, is_active, attributes, created_at, created_by, updated_at, updated_by, row_version)
                        values ($1, $2, $3, $4::jsonb, $5, true, $6::jsonb, $7, $8, $7, $8, 1)
                        on conflict (list_id, lower(code)) do nothing
                        """, cancellationToken, Guid.CreateVersion7(now), listId, item.Code, label.ToJsonString(), item.Seq, item.Attributes.ToJsonString(), now, system).ConfigureAwait(false);
                }
            }

            if (own)
            {
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return changed;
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
