using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Identity;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The effective-access viewer (FR-ADM-ROL-05; slice S1.74a, R-1262): "can this user do X on this record, and why". The answer is the engine's own: every role the user
/// holds today is asked one at a time through a real <see cref="AccessEngine"/> given only that role and its assignment (same scope rules, same company of the
/// assignment, same field rules), and the record is read through the resource's own record check (<see cref="ResourceAccess.ReadAccess"/>), so nothing is
/// re-implemented here. A scope reaches a record the same way for every action of the resource (scopes are per resource), so the record check asks with the
/// resource's read action. The caller must be able to read the record themselves, otherwise "not found"; the one exception is a record of an ordinary kind named by its number
/// (<see cref="IExplainableRecord"/>, G26, R-3926), about which nothing but the yes or no and the roles is told.
/// </summary>
public sealed class AccessExplainer(
    ITenantConnectionProvider tenant,
    IClock clock,
    ICallerAccess caller,
    IWorkforceDirectory workforce,
    ResourceCatalog resources,
    IServiceProvider services,
    IEnumerable<IExplainableRecord> ordinary,
    ISensitiveAccessLog accessLog) : IAccessExplainer
{
    private const int MaxNumberLength = 60;

    public Task<AccessExplanation?> ExplainAsync(Guid userId, string permission, Guid? recordId, string? field, CancellationToken cancellationToken) =>
        ExplainAsync(userId, permission, recordId, field, mustRead: true, cancellationToken);

    public async Task<AccessExplanation?> ExplainNumberAsync(Guid userId, string permission, Guid companyId, string number, string? field, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(permission);
        ArgumentNullException.ThrowIfNull(number);
        var resource = AccessDb.ResourceOf(permission);
        if (number.Trim() is not { Length: > 0 and <= MaxNumberLength } wanted
            || ordinary.FirstOrDefault(o => string.Equals(o.Resource, resource, StringComparison.Ordinal)) is not { } kind
            || resources.Find(resource)?.ReadAccess is not { } read
            || !await caller.CoversCompanyAsync(SecurityAdminPermissions.AccessExplain, companyId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // A number without a record is asked about as a record nobody reaches: the answer is the same "no".
        var found = await kind.FindAsync(companyId, wanted, cancellationToken).ConfigureAwait(false);
        var reads = found is { } id && await read(services, id, cancellationToken).ConfigureAwait(false) is not null;
        if (await ExplainAsync(userId, permission, found ?? Guid.CreateVersion7(clock.UtcNow), field, mustRead: false, cancellationToken).ConfigureAwait(false) is not { } answer)
        {
            return null;
        }

        if (!reads)
        {
            await accessLog.RecordAsync(resource, found, ["reach"], "view", found is null ? 0 : 1, cancellationToken).ConfigureAwait(false); // before the answer
        }

        return answer with { RecordId = reads ? found : null, RecordNumber = wanted, Unread = !reads };
    }

    private async Task<AccessExplanation?> ExplainAsync(Guid userId, string permission, Guid? recordId, string? field, bool mustRead, CancellationToken cancellationToken)
    {
        if (!await caller.HoldsAsync(SecurityAdminPermissions.AccessExplain, cancellationToken).ConfigureAwait(false) || string.IsNullOrWhiteSpace(permission))
        {
            return null;
        }

        var dot = permission.LastIndexOf('.');
        var resource = dot > 0 ? permission[..dot] : string.Empty;
        var target = resources.Find(resource);
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        if (!await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from iam.users where id = $1 and not is_deleted)", cancellationToken, userId).ConfigureAwait(false)
            || !await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from iam.permissions where code = $1 and retired_at is null)", cancellationToken, permission).ConfigureAwait(false))
        {
            return null;
        }

        if ((recordId is not null || field is not null) && target is null)
        {
            return null;
        }

        // What a person holds is told for the companies the viewer's own right covers; a person who reaches further is "not found" (S1.98).
        if (!await CoveredAsync(c, userId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // The viewer itself must see the record (and its field): the answer must not tell it anything about records outside its own access.
        if (mustRead && recordId is { } id && (target!.ReadAccess is null || await target.ReadAccess(services, id, cancellationToken).ConfigureAwait(false) is null))
        {
            return null;
        }

        var fieldInfo = field is null ? null : target!.Fields.Find(field);
        if (field is not null && fieldInfo is null && !field.StartsWith(FieldAccessMap.CustomPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var fieldClass = fieldInfo?.FieldClass ?? (field is null ? null : FieldClassOverlay.Current?.ClassOf(resource, field));
        var snapshot = await AccessSnapshot.LoadAsync(c, null, userId, today, cancellationToken).ConfigureAwait(false);
        var held = await HeldAsync(c, userId, today, cancellationToken).ConfigureAwait(false);
        var lines = new List<AccessExplainRole>();
        var allowed = false;
        FieldAccessLevel? fieldLevel = null;
        var update = resource + ".update";
        bool? changes = field is null || !await IdentityDb.ScalarAsync<bool>(c, null, "select exists (select 1 from iam.permissions where code = $1 and retired_at is null)", cancellationToken, update).ConfigureAwait(false) ? null : false;
        foreach (var assignment in snapshot.Assignments)
        {
            if (!snapshot.Roles.TryGetValue(assignment.RoleId, out var role))
            {
                continue;
            }

            var holds = role.Permissions.Contains(permission);
            var scope = target is null ? null : role.ScopeFor(resource);
            bool? reaches = null;
            if (recordId is { } record && target?.ReadAccess is { } read)
            {
                reaches = scope is not null && await read(new OneRole(services, Engine(userId, assignment, role, resource)), record, cancellationToken).ConfigureAwait(false) is not null;
            }

            string? level = null;
            string? rule = null;
            bool? changesField = null;
            if (field is not null)
            {
                var value = role.FieldLevel(resource, field, fieldClass, fieldInfo?.DesignClass);
                (level, rule) = (Level(value), RuleOf(role, resource, field, fieldClass));
                changesField = changes is null ? null : value == FieldAccessLevel.Editable && role.Permissions.Contains(update) && reaches is not false && scope is not null;
                changes = changesField is true ? true : changes;
                if (role.Permissions.Contains(resource + ".read") && reaches is not false && scope is not null)
                {
                    fieldLevel = fieldLevel is { } current && current >= value ? current : value;
                }
            }

            allowed |= holds && (recordId is null || reaches == true);
            var (source, from, to) = held.TryGetValue((assignment.RoleId, assignment.CompanyId, assignment.CreatedAt), out var h) ? h : ("direct", today, (DateOnly?)null);
            lines.Add(new AccessExplainRole(assignment.RoleId, held.Codes.GetValueOrDefault(assignment.RoleId, assignment.RoleId.ToString()), source, assignment.CompanyId, from, to,
                holds, scope?.Kind, reaches, level, rule, changesField));
        }

        var active = await IdentityDb.ScalarAsync<bool>(c, null, """
            select u.status = 'active' and (cr.locked_until is null or cr.locked_until <= $2) from iam.users u left join iam.user_credentials cr on cr.user_id = u.id where u.id = $1
            """, cancellationToken, userId, clock.UtcNow).ConfigureAwait(false);
        return new AccessExplanation(userId, permission, resource, recordId, allowed, field, fieldClass, field is null ? null : Level(fieldLevel ?? FieldAccessLevel.Hidden),
            [.. lines.OrderByDescending(l => l.HoldsPermission).ThenBy(l => l.RoleCode, StringComparer.Ordinal)], active, changes);
    }

    /// <summary>Whether the viewer's right covers every company the person's roles reach today, directly or through a group, and their own company; for a person with neither: all companies.</summary>
    private async Task<bool> CoveredAsync(NpgsqlConnection c, Guid userId, CancellationToken ct)
    {
        var companies = await ApiClientService.ReadAsync(c, null, """
            select company_id from iam.user_roles where user_id = $1 and (valid_to is null or valid_to > $2)
            union
            select gr.company_id from iam.user_group_members m join iam.user_group_roles gr on gr.group_id = m.group_id where m.user_id = $1 and (gr.valid_to is null or gr.valid_to > $2)
            union
            select default_company_id from iam.users where id = $1 and default_company_id is not null
            """, r => r.IsDBNull(0) ? (Guid?)null : r.GetGuid(0), ct, userId, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime)).ConfigureAwait(false);
        foreach (var company in companies.Count == 0 ? [null] : companies)
        {
            if (!await caller.CoversCompanyAsync(SecurityAdminPermissions.AccessExplain, company, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>An engine that holds exactly one role of the user, with the resource's read permission so its record check can run, and the role's scopes and field rules.</summary>
    private AccessEngine Engine(Guid userId, Assignment assignment, RoleRules role, string resource)
    {
        var only = new RoleRules { IsPrivileged = role.IsPrivileged };
        only.Permissions.Add(resource + ".read");
        foreach (var (key, value) in role.Scopes)
        {
            only.Scopes[key] = value;
        }

        foreach (var (key, value) in role.Fields)
        {
            only.Fields[key] = value;
        }

        return new AccessEngine(tenant, clock, new Sample(userId), workforce)
        {
            PresetSnapshot = new AccessSnapshot([assignment], new Dictionary<Guid, RoleRules> { [assignment.RoleId] = only }),
        };
    }

    private static string RuleOf(RoleRules role, string resource, string field, string? fieldClass) =>
        role.Fields.ContainsKey((resource, field)) ? field
        : field.StartsWith(FieldAccessMap.CustomPrefix, StringComparison.Ordinal) && role.Fields.ContainsKey((resource, "custom")) ? "custom"
        : fieldClass is not null && role.Fields.ContainsKey((resource, RoleRules.ClassPrefix + fieldClass)) ? RoleRules.ClassPrefix + fieldClass
        : fieldClass is not null && role.Fields.ContainsKey((RoleRules.AnyResource, RoleRules.ClassPrefix + fieldClass)) ? "*." + RoleRules.ClassPrefix + fieldClass
        : "default";

    private static string Level(FieldAccessLevel level) => level switch
    {
        FieldAccessLevel.Hidden => "hidden",
        FieldAccessLevel.Masked => "masked",
        FieldAccessLevel.ReadOnly => "read_only",
        _ => "editable",
    };

    /// <summary>How the user holds each assignment (direct or through a group) with its dates, keyed as the snapshot keys an assignment, and the roles' codes.</summary>
    private static async Task<Holdings> HeldAsync(NpgsqlConnection c, Guid userId, DateOnly today, CancellationToken ct)
    {
        var rows = await ApiClientService.ReadAsync(c, null, """
            select ur.role_id, ur.company_id, ur.created_at, 'direct', ur.valid_from, ur.valid_to, r.code from iam.user_roles ur join iam.roles r on r.id = ur.role_id
            where ur.user_id = $1 and ur.valid_from <= $2 and (ur.valid_to is null or ur.valid_to > $2)
            union all
            select gr.role_id, gr.company_id, gr.created_at, 'group:' || g.code, gr.valid_from, gr.valid_to, r.code from iam.user_group_roles gr
            join iam.user_group_members m on m.group_id = gr.group_id and m.user_id = $1 join iam.user_groups g on g.id = gr.group_id join iam.roles r on r.id = gr.role_id
            where gr.valid_from <= $2 and (gr.valid_to is null or gr.valid_to > $2)
            """, r => (Role: r.GetGuid(0), Company: r.IsDBNull(1) ? (Guid?)null : r.GetGuid(1), Created: r.GetFieldValue<DateTimeOffset>(2), Source: r.GetString(3),
                From: r.GetFieldValue<DateOnly>(4), To: r.IsDBNull(5) ? (DateOnly?)null : r.GetFieldValue<DateOnly>(5), Code: r.GetString(6)), ct, userId, today).ConfigureAwait(false);
        var holdings = new Holdings();
        foreach (var row in rows)
        {
            holdings[(row.Role, row.Company, row.Created)] = (row.Source, row.From, row.To);
            holdings.Codes[row.Role] = row.Code;
        }

        return holdings;
    }

    private sealed class Holdings : Dictionary<(Guid Role, Guid? Company, DateTimeOffset Created), (string Source, DateOnly From, DateOnly? To)>
    {
        public Dictionary<Guid, string> Codes { get; } = [];
    }

    private sealed record Sample(Guid UserId) : ICurrentActor;

    /// <summary>The request's services, with the access engine of one role in place of the caller's.</summary>
    private sealed class OneRole(IServiceProvider inner, AccessEngine engine) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IDataScopeFilter) || serviceType == typeof(IFieldAccess) || serviceType == typeof(IPermissionChecker) ? engine : inner.GetService(serviceType);
    }
}
