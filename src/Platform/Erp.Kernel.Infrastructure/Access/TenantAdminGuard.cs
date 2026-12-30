using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// "The last tenant admin cannot be removed or disabled" (spec 02 BR, spec 04 ROL BR; slice S1.06 item 9). A tenant
/// admin is a user who is not a system user, not archived or deleted, and holds an open-ended (no end date) assignment
/// of the role <c>tenant_admin</c> that has already started (review S1.06 finding 4: a future start does not count),
/// directly or through an active group. Every change that can remove one (user status,
/// ending an assignment, archiving a role or group, removing a group member or group role) counts before and after the
/// change inside the same transaction and is refused when it would leave none: no active one when there was one, or
/// none at all (invited and locked included) when there was one.
/// <para>
/// Those of all companies count by themselves (review S1.94, R-2980): only they change what the whole customer shares, so an administrator of one company does not replace the last of them. A customer
/// that has none of all companies still never loses its last administrator. While the customer has one company, the role for it covers all (R-2981).
/// </para>
/// </summary>
internal static class TenantAdminGuard
{
    public const string LastAdmin = "errors.tenant_admin.last_admin";

    /// <summary>
    /// The administrators of all companies (<paramref name="Active"/>, <paramref name="Any"/>: invited and locked included), and those of any company; <paramref name="Staying"/> and
    /// <paramref name="StayingOfSome"/>: the active ones whose account has no end date (S1.94b).
    /// </summary>
    public sealed record Count(long Active, long Any, long ActiveOfSome, long AnyOfSome, long Staying, long StayingOfSome);

    /// <summary>
    /// Takes the guard's lock (one such change at a time per customer) and counts the tenant admins. <paramref name="withSoleCompany"/>: whether a role for the customer's only company counts for
    /// all (R-2981); false asks what holds once there is a second one.
    /// </summary>
    public static async Task<Count> CountAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateOnly today, CancellationToken ct, bool withSoleCompany = true)
    {
        await LockAsync(c, tx, ct).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, tx, Admins + """
            select count(*) filter (where a.everywhere and u.status = 'active'), count(*) filter (where a.everywhere), count(*) filter (where u.status = 'active'), count(*),
                count(*) filter (where a.everywhere and u.status = 'active' and u.access_valid_to is null), count(*) filter (where u.status = 'active' and u.access_valid_to is null)
            from iam.users u join admins a on a.user_id = u.id
            where not u.is_system and not u.is_deleted and u.status in ('invited', 'active', 'locked') and u.access_limit is null
            """, today, withSoleCompany);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return new Count(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5));
    }

    /// <summary>
    /// Whether an end (or an earlier end) of this person's access would leave the customer without a tenant administrator who stays (S1.94b, R-3111): asked before the date is written. The others
    /// count only while they are active and have no end date of their own.
    /// </summary>
    public static async Task<bool> EndsLastAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid user, DateOnly today, CancellationToken ct)
    {
        await LockAsync(c, tx, ct).ConfigureAwait(false);
        return await IdentityDb.ScalarAsync<bool>(c, tx, Admins + """
            , staying as (
                select a.everywhere from admins a join iam.users u on u.id = a.user_id
                where u.id <> $3 and not u.is_system and not u.is_deleted and u.status = 'active' and u.access_valid_to is null
            )
            select exists (
                select 1 from admins a join iam.users u on u.id = a.user_id
                where u.id = $3 and u.status in ('invited', 'active', 'locked')
                  and ((a.everywhere and not exists (select 1 from staying where everywhere)) or not exists (select 1 from staying)))
            """, ct, today, true, user).ConfigureAwait(false);
    }

    /// <summary>Whether the customer has active tenant administrators, but the last day of every one of them is over (S1.94b) or they left (G24): nobody there can sign in as one. Named by <c>migrate</c>.</summary>
    public static async Task<bool> AllEndedAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateOnly today, DateOnly customerToday, CancellationToken ct) =>
        await IdentityDb.ScalarAsync<bool>(c, tx, Admins + """
            select coalesce(bool_and(u.access_limit is not null or coalesce(u.access_valid_to < $3, false)), false) from iam.users u join admins a on a.user_id = u.id
            where not u.is_system and not u.is_deleted and u.status = 'active'
            """, ct, today, true, customerToday).ConfigureAwait(false);

    /// <summary>Whether the customer has active tenant administrators, but every one of them has an end date (S1.94b, R-3182): when the last of these days is over nobody administers it. Named by <c>migrate</c>.</summary>
    public static async Task<bool> NobodyStaysAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateOnly today, CancellationToken ct) =>
        await CountAsync(c, tx, today, ct).ConfigureAwait(false) is { ActiveOfSome: > 0, StayingOfSome: 0 } or { Active: > 0, Staying: 0 };

    private static Task<int> LockAsync(NpgsqlConnection c, NpgsqlTransaction tx, CancellationToken ct) =>
        IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('iam.tenant_admin_guard'))", ct);

    /// <summary>Who holds the role open-ended ($1: today; $2: whether a role for the customer's only company counts for all).</summary>
    private const string Admins = $"""
        with admin_role as (
            select id from iam.roles where lower(code) = 'tenant_admin' and not is_deleted and is_active
        ), held as (
            select ur.user_id, ur.company_id from iam.user_roles ur where ur.role_id in (select id from admin_role) and ur.valid_from <= $1 and ur.valid_to is null
            union all
            select m.user_id, gr.company_id from iam.user_group_roles gr
            join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
            join iam.user_group_members m on m.group_id = gr.group_id
            where gr.role_id in (select id from admin_role) and gr.valid_from <= $1 and gr.valid_to is null
        ), admins as (
            select user_id, bool_or(company_id is null or ($2 and company_id = {AccessDb.SoleCompanySql})) as everywhere from held group by user_id
        )

        """;

    /// <summary>True when the change made since <paramref name="before"/> removed the last tenant admin of all companies, or the last one of any; one whose access ends on a date does not replace one who stays.</summary>
    public static async Task<bool> RemovedLastAsync(NpgsqlConnection c, NpgsqlTransaction tx, Count before, DateOnly today, CancellationToken ct)
    {
        var after = await CountAsync(c, tx, today, ct).ConfigureAwait(false);
        return (before.Active > 0 && after.Active == 0) || (before.Any > 0 && after.Any == 0)
            || (before.ActiveOfSome > 0 && after.ActiveOfSome == 0) || (before.AnyOfSome > 0 && after.AnyOfSome == 0)
            || (before.Staying > 0 && after.Staying == 0) || (before.StayingOfSome > 0 && after.StayingOfSome == 0);
    }
}

/// <summary>
/// A second company ends the rule that a role for the only company covers the whole customer (R-2981), so it is refused while nobody is a tenant administrator of all companies: otherwise nobody
/// could change what the companies share. An archived company counts (R-2986): the rule ended when it was added.
/// </summary>
internal static class SecondCompanyRule
{
    public const string NoAdministrator = "errors.tenant_admin.needed_before_second_company";

    /// <summary>Asked in the transaction that adds <paramref name="adding"/> (created or taken out of the archive), before they are written.</summary>
    public static async Task<string?> ProblemAsync(NpgsqlTransaction tx, IReadOnlyCollection<Guid> adding, DateOnly today, CancellationToken ct)
    {
        var c = tx.Connection!;
        var admins = await TenantAdminGuard.CountAsync(c, tx, today, ct, withSoleCompany: false).ConfigureAwait(false); // its lock lets one company be added at a time
        if (admins.Any > 0)
        {
            return null;
        }

        var others = await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from org.companies where id <> all($1)", ct, (object)adding.ToArray()).ConfigureAwait(false);
        return others <= 1 && others + adding.Count >= 2 ? NoAdministrator : null;
    }

    /// <summary>Whether a customer with several companies has administrators, but none of all companies: nobody there changes what the companies share (named by <c>migrate</c>).</summary>
    public static async Task<bool> NobodyForAllAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateOnly today, CancellationToken ct) =>
        await TenantAdminGuard.CountAsync(c, tx, today, ct).ConfigureAwait(false) is { Any: 0, AnyOfSome: > 0 };
}
