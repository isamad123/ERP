using System.Data.Common;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// A held change of the whole customer is refused when it is asked for, with what to do, while nobody but the requester could decide it (review S1.94, R-2980): it is never left waiting for a
/// person who does not exist. A change of one company is not asked here.
/// </summary>
internal static class SecondPerson
{
    public const string Missing = "errors.maker_checker.nobody_else";

    /// <summary>Who decides a held change of a setting of the whole customer may also change it.</summary>
    public static readonly IReadOnlyList<string> OfSettings = [AccessControlPermissions.ApproveChanges, Contracts.Settings.SettingsPermissions.Update];

    /// <summary>
    /// The active people, other than the requester and <paramref name="gaining"/>, whose roles give every one of the permissions for all companies today (the reach of <see cref="AccessSnapshot.Covers"/>).
    /// With <paramref name="since"/> also those who were such a person at any time after it (R-3773): an account locked, disabled or archived, a last day, a role, a group, a membership or a right
    /// of a role ended after that moment, somebody who left after it and keeps the limited sign-in (R-3960: only then, never for as long as that sign-in lasts), and an account locked by wrong passwords, which opens again by itself. With <paramref name="company"/> also those who hold them for that company only.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> OthersAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid requester, IReadOnlyCollection<string> permissions, IReadOnlyCollection<Guid> gaining, DateTimeOffset now, CancellationToken ct,
        DateTimeOffset? since = null, Guid? company = null)
    {
        const string since6 = "$6::timestamptz";
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        // What ended after `since` still counts: in each table by the row's own last change, elsewhere by the event that recorded it.
        string Runs(string g) => $"({g}.valid_to is null or {g}.valid_to > $4 or {g}.updated_at >= {since6} or {g}.valid_to >= {since6}::date)";
        string InUse(string row) => $"((not {row}.is_deleted and {row}.is_active) or {row}.updated_at >= {since6})";
        string Events(params string[] types) => $"from aud.security_events e where e.occurred_at >= {since6} and e.event_type in ({string.Join(", ", types.Select(t => $"'{t}'"))})";
        await using var command = IdentityDb.Command(c, tx, $$"""
            with held as (
                select ur.user_id, ur.role_id from iam.user_roles ur
                where ur.valid_from <= $4 and {{Runs("ur")}} and (ur.company_id is null or ur.company_id = {{AccessDb.SoleCompanySql}} or ur.company_id = $7::uuid)
                union
                select m.user_id, gr.role_id from iam.user_group_roles gr
                join iam.user_groups g on g.id = gr.group_id and {{InUse("g")}}
                join (select group_id, user_id from iam.user_group_members
                      union
                      select split_part(e.subject, ':', 2)::uuid, (e.details #>> '{payload,user_id}')::uuid {{Events(AccessEvents.GroupMemberRemoved)}}) m on m.group_id = gr.group_id
                where gr.valid_from <= $4 and {{Runs("gr")}} and (gr.company_id is null or gr.company_id = {{AccessDb.SoleCompanySql}} or gr.company_id = $7::uuid)
            ), gives as (
                select rp.role_id, p.code from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id and p.retired_at is null and p.code = any($2)
                union
                select x.role_id, x.code from (select split_part(e.subject, ':', 2)::uuid as role_id, jsonb_array_elements_text(e.details #> '{payload,removed}') as code
                    {{Events(AccessEvents.RolePermissionsChanged)}}) x where x.code = any($2)
            )
            select u.id from iam.users u
            join held h on h.user_id = u.id
            join iam.roles r on r.id = h.role_id and {{InUse("r")}}
            join gives on gives.role_id = r.id
            where not u.is_system and not u.is_deleted and u.id <> $1 and u.id <> all($3)
              and ((u.status = 'active' and {{AccountEnd.OpenSql("u", "$5")}})
                   or ({{since6}} is not null and (u.access_limit is null or exists (select 1 {{Events(IdentityEvents.AccessLimited)}} and e.subject = 'iam.user:' || u.id)) and (
                       ((u.status = 'active' or (u.status = 'locked' and exists (select 1 from iam.user_credentials cr where cr.user_id = u.id and cr.locked_until is not null)))
                        and (u.access_valid_to is null or u.access_valid_to >= {{since6}}::date - 1 or exists (select 1 from aud.change_log l
                             where l.entity_type = 'iam.users' and l.entity_id = u.id and l.occurred_at >= {{since6}} and l.changes @> '[{"field": "access_valid_to"}]')))
                       or (u.status in ('locked', 'disabled', 'archived') and exists (select 1 {{Events(IdentityEvents.UserStatusChanged, IdentityEvents.UserLocked)}} and e.subject = 'iam.user:' || u.id)))))
            group by u.id having count(distinct gives.code) = cardinality($2)
            order by u.id
            """, requester, permissions.Distinct(StringComparer.Ordinal).ToArray(), gaining.ToArray(), today, await AccountEnd.TodayAsync(c, tx, now, ct).ConfigureAwait(false), since, company);
        return await AccessDb.IdsAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// How far back somebody still counts as the second person for a change that loosens a security setting (R-3773): as long as a change waits for its approval, and never less than the
    /// product's own period (the default of <c>iam.maker_checker.expiry_days</c>).
    /// </summary>
    public static async Task<DateTimeOffset> SinceAsync(NpgsqlConnection c, NpgsqlTransaction tx, DateTimeOffset now, CancellationToken ct) =>
        now.AddDays(-Math.Max(DefaultWaitDays, await AccessDb.SettingIntAsync(c, tx, IdentitySettings.MakerCheckerExpiryDays, DefaultWaitDays, ct).ConfigureAwait(false)));

    private const int DefaultWaitDays = 7;

    /// <summary>What an approver of a kernel change must hold for all companies, or null when it belongs to one company; the same rights as <c>ApproverProblemAsync</c> asks.</summary>
    public static async Task<IReadOnlyList<string>?> NeededAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateOnly today, CancellationToken ct)
    {
        const string approve = AccessControlPermissions.ApproveChanges;
        return change.Kind switch
        {
            AccessChange.Assign or AccessChange.AssignGroup or AccessChange.EndAssignment or AccessChange.EndGroupRole => change.CompanyId is null ? [approve, AccessControlPermissions.AssignRoles] : null,
            AccessChange.ChangeSetting or AccessChange.SetSetting => change.SettingLayer == "company" ? null : OfSettings,
            AccessChange.SaveBankAccount or AccessChange.DeleteBankAccount => null,
            AccessChange.ActivateWorkflowVersion => [approve, Contracts.Workflow.WorkflowPermissions.RoutesUpdate],
            AccessChange.SodRuleChange => [approve, SodPermissions.Manage],
            AccessChange.ChangeUserEmail => (await AccountReach.OfAsync(c, tx, change.UserId!.Value, today, ct).ConfigureAwait(false)).All
                ? [approve, Contracts.Identity.IdentityPermissions.ChangeEmail] : null,
            AccessChange.AuthenticatorOff => (await AccountReach.OfAsync(c, tx, change.UserId!.Value, today, ct).ConfigureAwait(false)).All
                ? [approve, Contracts.Identity.IdentityPermissions.ResetMfa] : null,
            _ => [approve],
        };
    }

    /// <summary>Who gains something by the change and so never decides it (FR-XM-32).</summary>
    public static async Task<IReadOnlyList<Guid>> GainingAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, CancellationToken ct)
    {
        if (change.Kind == AccessChange.AssignGroup)
        {
            await using var command = IdentityDb.Command(c, tx, "select user_id from iam.user_group_members where group_id = $1", change.GroupId);
            return await AccessDb.IdsAsync(command, ct).ConfigureAwait(false);
        }

        return change.Kind is AccessChange.Assign or AccessChange.AddMember or AccessChange.ChangeUserEmail or AccessChange.AuthenticatorOff && change.UserId is { } user ? [user] : [];
    }
}

/// <summary>A held change of a kernel service that may belong to the whole customer.</summary>
internal interface ICustomerWideHeldChange
{
    /// <summary>The rights an approver must hold for all companies, or null when the change belongs to one company. Asked in the transaction that stores the request.</summary>
    Task<IReadOnlyList<string>?> NeededForAllCompaniesAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>
/// Which companies the roles of an account reach (review S1.94, R-2982): whoever changes its e-mail address, status, password or second step takes the account over, so they need the right for every
/// one of them. Roles that start later count, because the account will hold them. A role counts when it gives anything that the shipped roles for
/// ordinary people (<c>employee</c>, <c>business_user</c>, <c>approver</c>) do not give, or gives it for more than one's own records where they do not (R-2984 as amended by R-2989), so whoever looks
/// after accounts keeps ordinary people.
/// </summary>
/// <param name="All">A role for all companies.</param>
/// <param name="Companies">The companies named otherwise.</param>
internal sealed record AccountReach(bool All, IReadOnlyList<Guid> Companies)
{
    public const string NotCovered = "errors.user.reach_not_covered";

    /// <summary>The kind of scope a role (its alias) gives the resource of permission <c>p</c>: its own rule, else its rule for every resource (<see cref="RoleRules.ScopeFor"/>).</summary>
    private static string ScopeOf(string role) => $"""
        (select s.kind from iam.role_data_scopes rs join iam.data_scopes s on s.id = rs.data_scope_id and s.is_active
         where rs.role_id = {role}.id and rs.resource_type in (regexp_replace(p.code, '[.][^.]+$', ''), '*') order by rs.resource_type = '*' limit 1)
        """;

    public static async Task<AccountReach> OfAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid user, DateOnly today, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, $"""
            select distinct a.company_id from (
                select ur.role_id, ur.company_id from iam.user_roles ur where ur.user_id = $1 and (ur.valid_to is null or ur.valid_to > $2)
                union all
                select gr.role_id, gr.company_id from iam.user_group_roles gr
                join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
                join iam.user_group_members m on m.group_id = gr.group_id and m.user_id = $1
                where gr.valid_to is null or gr.valid_to > $2
            ) a join iam.roles r on r.id = a.role_id and r.is_active and not r.is_deleted
            where exists (
                select 1 from iam.role_permissions rp
                join iam.permissions p on p.id = rp.permission_id and p.retired_at is null
                where rp.role_id = r.id and not exists (
                    select 1 from iam.roles e join iam.role_permissions ep on ep.role_id = e.id and ep.permission_id = p.id
                    where lower(e.code) in ('employee', 'business_user', 'approver') and e.source = 'module' and not e.is_deleted and {ScopeOf("r")} in ('own', {ScopeOf("e")})))
            """, user, today);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var all = false;
        var companies = new List<Guid>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (await reader.IsDBNullAsync(0, ct).ConfigureAwait(false))
            {
                all = true;
            }
            else
            {
                companies.Add(reader.GetGuid(0));
            }
        }

        return new AccountReach(all, companies);
    }

    /// <summary>Whether the caller's right covers everything the account reaches; an account without such a role needs the permission only.</summary>
    public async Task<bool> CoveredByAsync(Erp.BuildingBlocks.Application.Security.ICallerAccess caller, string permission, CancellationToken ct)
    {
        if (All && !await caller.CoversCompanyAsync(permission, null, ct).ConfigureAwait(false))
        {
            return false;
        }

        foreach (var company in Companies)
        {
            if (!await caller.CoversCompanyAsync(permission, company, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }
}
