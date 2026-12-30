using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// Whose accounts a role given for a company shows (R-3345): the people of that company. A user belongs to a company by the default company, or by a role for it that is in force or starts later, held
/// directly or through a group; a role for all companies counts for every company when it is more than one of the shipped roles for ordinary people, or when the user has no default company; a user
/// with neither a default company nor any role belongs to nobody yet and is seen by every administrator. The caller always sees their own account. The data-scope filter (<see cref="AccessEngine"/>)
/// uses it for every table located only by a user, the console's own statements ask it here.
/// </summary>
internal static class PeopleReach
{
    /// <summary>True for a user of the companies <paramref name="companies"/> (uuid[]; null: all companies). <paramref name="u"/> is the alias of <c>iam.users</c>, <paramref name="today"/> a date.</summary>
    public static string Sql(string u, string companies, string today)
    {
        string Counts(string g) => $"""
            {g}.company_id = any({companies}) or ({g}.company_id is null and ({u}.default_company_id is null
                or not exists (select 1 from iam.roles pr_r where pr_r.id = {g}.role_id and pr_r.source = 'module' and lower(pr_r.code) in ('employee', 'business_user', 'approver'))))
            """;
        return $"""
            coalesce({companies}::uuid[] is null or {u}.default_company_id = any({companies})
             or exists (select 1 from iam.user_roles pr where pr.user_id = {u}.id and (pr.valid_to is null or pr.valid_to >= {today}) and ({Counts("pr")}))
             or exists (select 1 from iam.user_group_members pr_m join iam.user_groups pr_g on pr_g.id = pr_m.group_id and not pr_g.is_deleted join iam.user_group_roles pr on pr.group_id = pr_m.group_id
                        where pr_m.user_id = {u}.id and (pr.valid_to is null or pr.valid_to >= {today}) and ({Counts("pr")}))
             or ({u}.default_company_id is null and not exists (select 1 from iam.user_roles pr where pr.user_id = {u}.id) and not exists (select 1 from iam.user_group_members pr_m where pr_m.user_id = {u}.id)), false)
            """;
    }

    /// <summary>The companies one of the permissions covers for the caller; null when one of them covers all.</summary>
    public static async Task<Guid[]?> CompaniesAsync(NpgsqlConnection c, ICallerAccess caller, IReadOnlyCollection<string> permissions, CancellationToken ct)
    {
        foreach (var permission in permissions)
        {
            if (await caller.CoversCompanyAsync(permission, null, ct).ConfigureAwait(false))
            {
                return null;
            }
        }

        var all = new List<Guid>();
        await using (var command = IdentityDb.Command(c, null, "select id from org.companies"))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                all.Add(reader.GetGuid(0));
            }
        }

        var covered = new List<Guid>();
        foreach (var company in all)
        {
            foreach (var permission in permissions)
            {
                if (await caller.CoversCompanyAsync(permission, company, ct).ConfigureAwait(false))
                {
                    covered.Add(company);
                    break;
                }
            }
        }

        return [.. covered];
    }

    /// <summary>Whether the caller's permission covers a company the user belongs to; false for an unknown or deleted user.</summary>
    public static async Task<bool> SeesAsync(NpgsqlConnection c, NpgsqlTransaction? tx, ICallerAccess caller, string permission, Guid user, Guid me, DateOnly today, CancellationToken ct)
    {
        var companies = await CompaniesAsync(c, caller, [permission], ct).ConfigureAwait(false);
        return await IdentityDb.ScalarAsync<bool>(c, tx, $"select exists (select 1 from iam.users u where u.id = $1 and not u.is_deleted and (u.id = $2 or {Sql("u", "$3", "$4")}))", ct, user, me, companies, today).ConfigureAwait(false);
    }

    /// <summary>The users of the companies, for the data-scope filter.</summary>
    public static async Task<IReadOnlyList<Guid>> UsersAsync(NpgsqlConnection c, IReadOnlyList<Guid> companies, Guid me, DateOnly today, CancellationToken ct)
    {
        var users = new List<Guid>();
        await using var command = IdentityDb.Command(c, null, $"select u.id from iam.users u where u.id = $1 or {Sql("u", "$2", "$3")}", me, companies.ToArray(), today);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            users.Add(reader.GetGuid(0));
        }

        return users;
    }
}
