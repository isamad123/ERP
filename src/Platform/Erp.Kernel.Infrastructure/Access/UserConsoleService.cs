using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The administrator's views over users (slice S1.13a): the user list with roles, companies and second-factor state, the
/// access data of one user, the small people lookup, and the two single-item revocations of the user record. Every value is
/// a parameter. Reads need <c>iam.users.read</c>; the endpoints check it, and the lookup checks its own rule. Everybody sees the people of the companies their right covers
/// (<see cref="PeopleReach"/>, R-3345); whoever gives roles also finds a person of another company, by the whole user name or e-mail address only (no other filter of the list ever answers with such a row), to give them a role for the own one.
/// </summary>
public sealed class UserConsoleService(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, ICallerAccess caller) : IUserConsoleService
{
    private const int DefaultPage = 50;
    private const int MaxPage = 200;
    private const int LookupPage = 20;
    private const string ReadUsers = "iam.users.read";

    public async Task<UserOverviewPage> OverviewAsync(UserOverviewQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit <= 0 ? DefaultPage : query.Limit, 1, MaxPage);
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var search = string.IsNullOrWhiteSpace(query.Search) ? null : "%" + EscapeLike(query.Search.Trim()) + "%";
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var companies = await PeopleReach.CompaniesAsync(c, caller, [ReadUsers], cancellationToken).ConfigureAwait(false);
        var whole = await WholeNameAsync(query.Search, cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, null, $"""
            with active_roles as (
                select ur.user_id, ur.role_id, ur.company_id
                from iam.user_roles ur
                join iam.roles r on r.id = ur.role_id and not r.is_deleted
                where ur.valid_from <= $1 and (ur.valid_to is null or ur.valid_to >= $1)
            )
            select u.id, u.username, u.display_name, u.email, u.status, u.last_login_at, u.default_company_id, u.access_valid_to,
                   exists (select 1 from iam.mfa_devices m where m.user_id = u.id and m.status = 'active') as has_mfa,
                   coalesce((select jsonb_agg(jsonb_build_object('id', r.id, 'code', r.code, 'name', r.name_i18n) order by r.code)
                             from (select distinct role_id from active_roles a where a.user_id = u.id) x
                             join iam.roles r on r.id = x.role_id), '[]'::jsonb) as roles,
                   coalesce((select array_agg(distinct a.company_id) filter (where a.company_id is not null) from active_roles a where a.user_id = u.id), array[]::uuid[]) as companies,
                   exists (select 1 from active_roles a where a.user_id = u.id and a.company_id is null) as all_companies,
                   not {AccountEnd.DaySql("u", "$9")} as access_ended, o.of_another_company
            from iam.users u cross join lateral (select not (u.id = $10 or {PeopleReach.Sql("u", "$11", "$1")}) as of_another_company) o
            where not u.is_deleted and not u.is_system
              and (not o.of_another_company
                   or ((lower(u.username) = $12::text or lower(u.email) = $12::text) and $3::text is null and $4::uuid is null and $5::uuid is null and $6::boolean is null))
              and ($2::text is null or meta.search_fold(u.username) ilike meta.search_fold($2) or meta.search_fold(u.email) ilike meta.search_fold($2) or meta.search_fold(u.display_name) ilike meta.search_fold($2))
              and ($3::text is null or u.status = $3)
              and ($4::uuid is null or exists (select 1 from active_roles a where a.user_id = u.id and a.role_id = $4))
              and ($5::uuid is null or u.default_company_id = $5
                   or exists (select 1 from active_roles a where a.user_id = u.id and (a.company_id = $5 or a.company_id is null)))
              and ($6::boolean is null or $6 = exists (select 1 from iam.mfa_devices m where m.user_id = u.id and m.status = 'active'))
              and ($7::text is null or lower(u.username) > $7)
            order by lower(u.username)
            limit $8
            """, today, search, query.Status, query.RoleId, query.CompanyId, query.HasMfa, string.IsNullOrEmpty(query.Cursor) ? null : query.Cursor.ToLowerInvariant(), limit + 1, await AccountEnd.TodayAsync(c, null, clock.UtcNow, cancellationToken).ConfigureAwait(false),
            actor.UserId, companies, whole);
        var items = new List<UserOverviewItem>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var roles = new List<RoleChip>();
                using (var json = JsonDocument.Parse(reader.GetString(9)))
                {
                    foreach (var element in json.RootElement.EnumerateArray())
                    {
                        roles.Add(new RoleChip(element.GetProperty("id").GetGuid(), element.GetProperty("code").GetString()!, Names(element.GetProperty("name"))));
                    }
                }

                if (reader.GetBoolean(13))
                {
                    items.Add(new UserOverviewItem(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), null, null, null, false, [], [], false) { OfAnotherCompany = true });
                    continue;
                }

                items.Add(new UserOverviewItem(
                    reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5), reader.IsDBNull(6) ? null : reader.GetGuid(6),
                    reader.IsDBNull(7) ? null : DateOnly.FromDateTime(reader.GetDateTime(7)), reader.GetBoolean(8), roles,
                    reader.GetFieldValue<Guid[]>(10), reader.GetBoolean(11)) { AccessEnded = reader.GetBoolean(12) });
            }
        }

        var boxes = await AuthenticatorDemand.OfAsync(c, null, [.. items.Where(i => !i.OfAnotherCompany).Select(i => i.Id)], await AuthenticatorStart.ReadAsync(c, null, cancellationToken).ConfigureAwait(false), today, cancellationToken).ConfigureAwait(false);
        items = [.. items.Select(i => boxes.TryGetValue(i.Id, out var box) ? i with { MfaRequired = box.Required } : i)];
        var next = items.Count > limit ? items[limit - 1].Username.ToLowerInvariant() : null;
        return new UserOverviewPage(next is null ? items : items.Take(limit).ToList(), next);
    }

    public async Task<UserAccessView?> AccessAsync(Guid userId, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        if (!await PeopleReach.SeesAsync(c, null, caller, ReadUsers, userId, actor.UserId, today, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var roles = new List<UserRoleLine>();
        await using (var command = IdentityDb.Command(c, null, """
            select ur.id, ur.role_id, r.code, r.name_i18n, ur.company_id, ur.valid_from, ur.valid_to, ur.reason, ur.created_by, cb.display_name, ur.approved_by, ab.display_name
            from iam.user_roles ur join iam.roles r on r.id = ur.role_id
            left join iam.users cb on cb.id = ur.created_by left join iam.users ab on ab.id = ur.approved_by
            where ur.user_id = $1 order by ur.valid_from desc, r.code, ur.id
            """, userId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                roles.Add(ReadRole(reader, today));
            }
        }

        var groups = new List<UserGroupLine>();
        await using (var command = IdentityDb.Command(c, null, """
            select g.id, g.code, g.name_i18n from iam.user_group_members m join iam.user_groups g on g.id = m.group_id
            where m.user_id = $1 and not g.is_deleted order by g.code
            """, userId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                groups.Add(new UserGroupLine(reader.GetGuid(0), reader.GetString(1), Names(reader.GetString(2)), []));
            }
        }

        for (var i = 0; i < groups.Count; i++)
        {
            var rows = new List<UserRoleLine>();
            await using var command = IdentityDb.Command(c, null, """
                select gr.id, gr.role_id, r.code, r.name_i18n, gr.company_id, gr.valid_from, gr.valid_to, gr.reason
                from iam.user_group_roles gr join iam.roles r on r.id = gr.role_id
                where gr.group_id = $1 order by gr.valid_from desc, r.code, gr.id
                """, groups[i].GroupId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add(ReadRole(reader, today));
            }

            groups[i] = groups[i] with { Roles = rows };
        }

        // Effective data scopes: the scopes of the roles in force today, direct or through a group, with where each comes from.
        var scopes = new List<UserScopeLine>();
        await using (var command = IdentityDb.Command(c, null, """
            select rds.resource_type, s.id, s.code, s.kind, s.name_i18n, r.code, src.source
            from (
                select ur.role_id, 'role' as source from iam.user_roles ur
                where ur.user_id = $1 and ur.valid_from <= $2 and (ur.valid_to is null or ur.valid_to >= $2)
                union
                select gr.role_id, 'group:' || g.code from iam.user_group_members m
                join iam.user_groups g on g.id = m.group_id and not g.is_deleted
                join iam.user_group_roles gr on gr.group_id = g.id
                where m.user_id = $1 and gr.valid_from <= $2 and (gr.valid_to is null or gr.valid_to >= $2)
            ) src
            join iam.roles r on r.id = src.role_id and not r.is_deleted
            join iam.role_data_scopes rds on rds.role_id = r.id
            join iam.data_scopes s on s.id = rds.data_scope_id
            order by rds.resource_type, r.code, src.source
            """, userId, today))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                scopes.Add(new UserScopeLine(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3), Names(reader.GetString(4)), reader.GetString(5), reader.GetString(6)));
            }
        }

        var delegations = new List<UserDelegationLine>();
        await using (var command = IdentityDb.Command(c, null, """
            select d.id, d.from_user_id, f.display_name, d.to_user_id, t.display_name, d.valid_from, d.valid_to, d.status, d.reason
            from iam.delegations d join iam.users f on f.id = d.from_user_id join iam.users t on t.id = d.to_user_id
            where d.from_user_id = $1 or d.to_user_id = $1 order by d.valid_from desc, d.id
            """, userId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                delegations.Add(new UserDelegationLine(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3), reader.GetString(4),
                    reader.GetFieldValue<DateTimeOffset>(5), reader.GetFieldValue<DateTimeOffset>(6), reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8)));
            }
        }

        var factors = new List<UserMfaLine>();
        await using (var command = IdentityDb.Command(c, null, """
            select id, kind, label, status, created_at, last_used_at from iam.mfa_devices
            where user_id = $1 and status <> 'revoked' order by created_at, id
            """, userId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                factors.Add(new UserMfaLine(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                    reader.GetFieldValue<DateTimeOffset>(4), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
            }
        }

        var devices = new List<UserDeviceLine>();
        await using (var command = IdentityDb.Command(c, null, """
            select id, label, created_at, expires_at, last_used_at from iam.trusted_devices
            where user_id = $1 and revoked_at is null and expires_at > $2 order by created_at, id
            """, userId, now))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                devices.Add(new UserDeviceLine(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2),
                    reader.GetFieldValue<DateTimeOffset>(3), reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4)));
            }
        }

        var ended = await IdentityDb.ScalarAsync<bool>(c, null, "select not " + AccountEnd.DaySql("u", "$2") + " from iam.users u where u.id = $1", cancellationToken, userId, await AccountEnd.TodayAsync(c, null, now, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        return new UserAccessView(userId, roles, groups, scopes, delegations, factors, devices) { AccessEnded = ended, Leaver = await LeaverAccess.LimitedAsync(c, null, userId, cancellationToken).ConfigureAwait(false), Authenticator = await BoxAsync(c, userId, factors, now, today, cancellationToken).ConfigureAwait(false) };
    }

    /// <summary>The box "needs an authenticator app" with its reasons by name, whether unticking waits for somebody, and until when the app must be set up (G28).</summary>
    private static async Task<UserAuthenticatorBox?> BoxAsync(NpgsqlConnection c, Guid userId, IReadOnlyList<UserMfaLine> factors, DateTimeOffset now, DateOnly today, CancellationToken cancellationToken)
    {
        if (await AuthenticatorDemand.OfAsync(c, null, userId, today, cancellationToken).ConfigureAwait(false) is not { } state)
        {
            return null;
        }

        var roles = new List<RoleChip>();
        await using (var command = IdentityDb.Command(c, null, "select id, code, name_i18n from iam.roles where id = any($1) order by code", (object)state.Roles.ToArray()))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                roles.Add(new RoleChip(reader.GetGuid(0), reader.GetString(1), Names(reader.GetString(2))));
            }
        }

        var days = await AccessDb.SettingIntAsync(c, null, IdentitySettings.MakerCheckerExpiryDays, 7, cancellationToken).ConfigureAwait(false);
        var waiting = await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from iam.maker_checker_requests where status = 'pending' and action_type = $1 and subject_id = $2 and created_at > $3)",
            cancellationToken, AccessChange.AuthenticatorOff, userId, now.AddDays(-days)).ConfigureAwait(false);
        DateTimeOffset? setUpBy = null;
        if (state.Required && !factors.Any(f => f.Status == "active"))
        {
            var policy = await IdentitySettings.ReadAsync(c, null, userId, now, cancellationToken).ConfigureAwait(false);
            var activated = await IdentityDb.ActivatedAtAsync(c, null, userId, cancellationToken).ConfigureAwait(false);
            setUpBy = activated is { } at ? policy.Mfa.GraceEndsAt(at) : null;
        }

        return new UserAuthenticatorBox(state.Required, state.ByHand, state.Everybody, roles, state.Unticked, state.DecidedAt, waiting, setUpBy);
    }

    public async Task<IReadOnlyList<PersonLookupItem>> PeopleAsync(string? search, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var like = string.IsNullOrWhiteSpace(search) ? null : "%" + EscapeLike(search.Trim()) + "%";
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, null, $"""
            select u.id, u.display_name, u.username
            from iam.users u
            where u.status = 'active' and not u.is_deleted and not u.is_system
              and ((($3::text is null or meta.search_fold(u.username) ilike meta.search_fold($3) or meta.search_fold(u.display_name) ilike meta.search_fold($3))
                    and (u.id = $1 or {PeopleReach.Sql("u", "$5", "$2")}))
                   or lower(u.username) = $6::text or lower(u.email) = $6::text)
            order by lower(u.display_name), u.id
            limit $4
            """, actor.UserId, today, like, LookupPage, await PeopleReach.CompaniesAsync(c, caller, IUserConsoleService.LookupPermissions, cancellationToken).ConfigureAwait(false),
            await WholeNameAsync(search, cancellationToken).ConfigureAwait(false));
        var list = new List<PersonLookupItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new PersonLookupItem(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        }

        return list;
    }

    public async Task<bool> RevokeSessionAsync(Guid userId, Guid sessionId, string? reason, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await PeopleReach.SeesAsync(c, tx, caller, IdentityPermissions.RevokeSessions, userId, actor.UserId, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (await IdentityDb.RevokeSessionAsync(c, tx, sessionId, userId, "admin_revoked", now, cancellationToken).ConfigureAwait(false) == 1)
        {
            await IdentityDb.RaiseAsync(c, tx, IdentityEvents.SessionsRevoked, userId, actor.UserId, now, new { reason = "admin_revoked", session = sessionId, device = await IdentityDb.DeviceOfSessionAsync(c, tx, sessionId, cancellationToken).ConfigureAwait(false), note = reason }, cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> RemoveTrustedDeviceAsync(Guid userId, Guid deviceId, string? reason, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await PeopleReach.SeesAsync(c, tx, caller, IdentityPermissions.RevokeSessions, userId, actor.UserId, DateOnly.FromDateTime(now.UtcDateTime), cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await TrustedDevices.RemoveAsync(c, tx, userId, deviceId, now, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// One assignment line. In force uses the access engine's '[)' range, so a role is shown ended on its end date, the day it stops (S1.63c, FR-KRN-IAM-16).
    /// A person's own assignment also names who gave it and who approved it, when it was held (columns 8 to 11).
    /// </summary>
    private static UserRoleLine ReadRole(NpgsqlDataReader reader, DateOnly today)
    {
        var from = DateOnly.FromDateTime(reader.GetDateTime(5));
        DateOnly? to = reader.IsDBNull(6) ? null : DateOnly.FromDateTime(reader.GetDateTime(6));
        var line = new UserRoleLine(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), Names(reader.GetString(3)), reader.IsDBNull(4) ? null : reader.GetGuid(4),
            from, to, reader.IsDBNull(7) ? null : reader.GetString(7), from <= today && (to is null || to > today));
        return reader.FieldCount <= 8 ? line : line with
        {
            AssignedBy = reader.GetGuid(8),
            AssignedByName = reader.IsDBNull(9) ? null : reader.GetString(9),
            ApprovedBy = reader.IsDBNull(10) ? null : reader.GetGuid(10),
            ApprovedByName = reader.IsDBNull(11) ? null : reader.GetString(11),
        };
    }

    private static Dictionary<string, string> Names(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Names(document.RootElement);
    }

    private static Dictionary<string, string> Names(JsonElement element)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                {
                    names[property.Name] = property.Value.GetString()!;
                }
            }
        }

        return names;
    }

    /// <summary>The search text as a whole user name or address, for whoever gives roles; null for everybody else.</summary>
    private async Task<string?> WholeNameAsync(string? search, CancellationToken cancellationToken) =>
        search?.Trim() is { Length: > 0 } text && await caller.HoldsAsync(AccessControlPermissions.AssignRoles, cancellationToken).ConfigureAwait(false) ? text.ToLowerInvariant() : null;

    private static string EscapeLike(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}
