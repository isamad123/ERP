using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Audit;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Views;
using Erp.Kernel.Infrastructure.Access;
using Erp.Kernel.Infrastructure.Audit;
using Erp.Kernel.Infrastructure.Identity;
using Erp.Kernel.Infrastructure.Settings;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Kernel.Infrastructure.Views;

/// <summary>
/// Which home set-up applies to a person (slice S1.91, R-2741): of the active roles the person holds today, for any company, the one that stands
/// first in the administrator's order. One query, shared by the web home, the mobile policy and the first sign-in.
/// </summary>
internal static class HomeLayoutStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    internal sealed record Resolved(
        HomeRole Role, IReadOnlyList<HomeTile> Tiles, IReadOnlyList<HomeTile> Cards, IReadOnlyList<string> Links, HomeWelcome? Welcome, string? Language);

    public static async Task<Resolved?> ResolveAsync(NpgsqlConnection c, NpgsqlTransaction? tx, Guid userId, DateOnly today, CancellationToken cancellationToken)
    {
        await using var command = IdentityDb.Command(c, tx, AccessSnapshot.AssignmentsCte + """
            select r.id, r.code, r.name_i18n::text, h.tiles::text, h.cards::text, h.links::text, h.welcome::text, btrim(h.language)
            from cfg.home_layouts h join iam.roles r on r.id = h.role_id and not r.is_deleted and r.is_active
            where h.role_id in (select role_id from valid)
            order by h.position, r.code
            limit 1
            """, userId, today);
        command.Parameters[1].NpgsqlDbType = NpgsqlDbType.Date;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new Resolved(
            new HomeRole(reader.GetGuid(0), reader.GetString(1), Parse<Dictionary<string, string>>(reader.GetString(2))),
            Parse<List<HomeTile>>(reader.GetString(3)),
            Parse<List<HomeTile>>(reader.GetString(4)),
            Parse<List<string>>(reader.GetString(5)),
            reader.IsDBNull(6) ? null : Parse<HomeWelcome>(reader.GetString(6)),
            reader.IsDBNull(7) ? null : reader.GetString(7));
    }

    /// <summary>
    /// R-2745: at a person's first sign-in the starting language of their role's set-up becomes the language of their user record, with a change
    /// log entry. Call before the sign-in stamps <c>last_login_at</c>, in the same transaction.
    /// </summary>
    public static async Task ApplyStartingLanguageAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string? before;
        await using (var first = IdentityDb.Command(c, tx, "select btrim(language) from iam.users where id = $1 and last_login_at is null for update", userId))
        {
            before = await first.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }

        if (before is null)
        {
            return;
        }

        var layout = await ResolveAsync(c, tx, userId, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false);
        if (layout?.Language is not { } language || language == before)
        {
            return;
        }

        // R-2831: a language the customer switched off since the set-up was saved is not written.
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var enabled = await SettingsStore.ResolveAsync(c, tx, [KernelSettingKeys.LocLanguagesEnabled], null, null, today, cancellationToken).ConfigureAwait(false);
        if (!Languages(enabled[KernelSettingKeys.LocLanguagesEnabled].Value).Contains(language))
        {
            return;
        }

        await IdentityDb.ExecuteAsync(c, tx, "update iam.users set language = $2, updated_at = $3, updated_by = $1, row_version = row_version + 1 where id = $1",
            cancellationToken, userId, language, now).ConfigureAwait(false);
        await AuditDb.AppendChangesAsync(c, tx, [new ChangeEntry(Guid.CreateVersion7(now), now, userId, ActorKinds.User, "iam.users", userId, null, "update",
            [new JsonObject { ["field"] = "language", ["before"] = before, ["after"] = language }], null, AuditAmbient.Current?.CorrelationId,
            AuditAmbient.Current?.IpAddress, AuditAmbient.Source, userId)], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The languages the customer has switched on (<c>loc.languages.enabled</c>).</summary>
    public static IReadOnlyList<string> Languages(JsonElement enabled) =>
        enabled.ValueKind == JsonValueKind.Array ? [.. enabled.EnumerateArray().Select(x => x.GetString() ?? "en")] : ["en", "ur"];

    private static T Parse<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
}
