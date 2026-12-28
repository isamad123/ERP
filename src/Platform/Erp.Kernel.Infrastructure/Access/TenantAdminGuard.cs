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

    /// <summary>The administrators of all companies (<paramref name="Active"/>, <paramref name="Any"/>: invited and locked included), and those of any company.</summary>
    public sealed record Count(long Active, long Any, long ActiveOfSome, long AnyOfSome);

    /// <summary>
    /// Takes the guard's lock (one such change at a time per customer) and counts the tenant admins. <paramref name="withSoleCompany"/>: whether a role for the customer's only company counts for
    /// all (R-2981); false asks what holds once there is a second one.
    /// </summary>
    public static async Task<Count> CountAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateOnly today, CancellationToken ct, bool withSoleCompany = true)
    {
        await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock(hashtext('iam.tenant_admin_guard'))", ct).ConfigureAwait(false);
        await using var command = IdentityDb.Command(c, tx, $"""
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
            select count(*) filter (where a.everywhere and u.status = 'active'), count(*) filter (where a.everywhere), count(*) filter (where u.status = 'active'), count(*)
            from iam.users u join admins a on a.user_id = u.id
            where not u.is_system and not u.is_deleted and u.status in ('invited', 'active', 'locked')
            """, today, withSoleCompany);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        return new Count(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    /// <summary>True when the change made since <paramref name="before"/> removed the last tenant admin of all companies, or the last one of any.</summary>
    public static async Task<bool> RemovedLastAsync(NpgsqlConnection c, NpgsqlTransaction tx, Count before, DateOnly today, CancellationToken ct)
    {
        var after = await CountAsync(c, tx, today, ct).ConfigureAwait(false);
        return (before.Active > 0 && after.Active == 0) || (before.Any > 0 && after.Any == 0)
            || (before.ActiveOfSome > 0 && after.ActiveOfSome == 0) || (before.AnyOfSome > 0 && after.AnyOfSome == 0);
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
