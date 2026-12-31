using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// Roles, assignments, groups, maker-checker and previews (slice S1.06 build items 2, 4, 6, 7, 8, 9). The rules that
/// the generated write endpoints could not apply, which CR-020 and CR-021 therefore closed, live here:
/// <list type="bullet">
/// <item>Nobody can give a role a permission they do not hold, or give anyone a role containing one (spec 02 BR); holding
/// it counts only for the companies and the records their own access covers (review CR-210); a
/// field rule can never open a field wider than the caller's own access to it. One exception (CR-210): a tenant
/// administrator may give a standard role to somebody else (<see cref="AdministratorMayGiveAsync"/>).</item>
/// <item>A role given for one company is given only by someone holding <c>iam.roles.assign</c> for that company (or for
/// all companies); only an all-companies assignment gives roles for all companies (ruling A).</item>
/// <item>With <c>iam.maker_checker.sensitive_roles</c> on, a change to, or an assignment of, a role holding a sensitive
/// permission waits for a second person (ruling Q6, CR-021).</item>
/// <item>The last tenant admin cannot be removed (<see cref="TenantAdminGuard"/>).</item>
/// </list>
/// Every change raises an <c>iam.*</c> event in iam.outbox_messages with the actor in <c>headers.actor</c> (S1.07 audit).
/// </summary>
public sealed partial class AccessAdministrationService(
    ITenantConnectionProvider tenant,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    ICallerAccess caller,
    IFieldAccess fieldAccess,
    ResourceCatalog resources,
    IServiceProvider services,
    IWorkforceDirectory workforce,
    ISensitiveAccessLog accessLog)
    : IRoleService, IAssignmentService, IMakerCheckerService, IAccessPreviewService
{
    public const string Forbidden = "errors.access.forbidden";

    /// <summary>A held request whose payload these services did not write (shared with the identity e-mail change, CR-062).</summary>
    public const string InvalidRequest = "errors.data.invalid_request";
    public const string CannotGrantUnheld = "errors.access.cannot_grant_unheld";
    public const string CompanyNotCovered = "errors.access.company_not_covered";
    public const string ReasonRequired = "errors.access.reason_required";
    public const string CodeInvalid = "errors.role.code_invalid";
    public const string NameRequired = "errors.role.name_required";
    public const string UnknownPermission = "errors.role.unknown_permission";
    public const string UnknownResource = "errors.role.unknown_resource";
    public const string UnknownField = "errors.role.unknown_field";
    public const string UnknownScope = "errors.role.unknown_scope";
    public const string AccessInvalid = "errors.role.access_invalid";
    public const string CopySourceNotFound = "errors.role.copy_source_not_found";
    public const string RowVersionRequired = "errors.data.row_version_required";
    public const string UserNotFound = "errors.assignment.user_not_found";
    public const string RoleNotFound = "errors.assignment.role_not_found";
    public const string CompanyNotFound = "errors.assignment.company_not_found";
    public const string DatesInvalid = "errors.assignment.dates_invalid";
    public const string EndInPast = "errors.assignment.end_in_past";
    public const string AlreadyEnded = "errors.assignment.already_ended";
    public const string MemberExists = "errors.group.member_exists";
    public const string NotPending = "errors.maker_checker.not_pending";
    public const string Expired = "errors.maker_checker.expired";
    public const string OwnRequest = "errors.maker_checker.own_request";
    public const string OwnGain = "errors.maker_checker.own_gain";
    public const string Duplicate = "errors.data.duplicate";
    public const string Overlap = "errors.data.overlap";
    public const string ConcurrencyConflict = "errors.data.concurrency_conflict";

    private static readonly string[] AccessLevels = ["hidden", "masked", "read_only", "editable"];

    private static DateOnly Today(DateTimeOffset now) => DateOnly.FromDateTime(now.UtcDateTime);

    // ================================================================== roles

    public Task<AccessResult> CreateAsync(CreateRole request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunAsync(AccessControlPermissions.ManageRoles, async (c, tx, now, by) =>
        {
            if (request.Code is not { } code || !CodePattern().IsMatch(code))
            {
                return AccessResult.Invalid(CodeInvalid);
            }

            if (!HasText(request.Name))
            {
                return AccessResult.Invalid(NameRequired);
            }

            Guid? source = null;
            if (request.CopyFromRoleId is { } fromId)
            {
                source = await IdentityDb.ScalarAsync<Guid?>(c, tx, "select id from iam.roles where id = $1 and not is_deleted", cancellationToken, fromId).ConfigureAwait(false);
            }
            else if (request.CopyFromBaseline is { } baseline)
            {
                source = await IdentityDb.ScalarAsync<Guid?>(c, tx, """
                    select id from iam.roles where lower(baseline_code) = lower($1) and source = 'module' and not is_deleted order by created_at, id limit 1
                    """, cancellationToken, baseline).ConfigureAwait(false);
            }

            if ((request.CopyFromRoleId is not null || request.CopyFromBaseline is not null) && source is null)
            {
                return AccessResult.Invalid(CopySourceNotFound);
            }

            var copied = source is { } s ? await AccessDb.RolePermissionsAsync(c, tx, s, cancellationToken).ConfigureAwait(false) : [];
            if (source is { } copiedFrom
                && !await CoversAsync(null, copied, await GivesAsync(c, tx, copiedFrom, cancellationToken).ConfigureAwait(false), null, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.Forbidden(CannotGrantUnheld);
            }

            var id = Guid.CreateVersion7(now);
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into iam.roles (id, code, name_i18n, description_i18n, source, baseline_code, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, 'tenant', (select baseline_code from iam.roles where id = $5), $6, $7, $6, $7)
                """, cancellationToken, id, code, Json(request.Name!), request.Description is null ? null : Json(request.Description), source, now, by).ConfigureAwait(false);
            if (source is { } from)
            {
                await IdentityDb.ExecuteAsync(c, tx, "insert into iam.role_permissions (role_id, permission_id) select $1, permission_id from iam.role_permissions where role_id = $2", cancellationToken, id, from).ConfigureAwait(false);
                await IdentityDb.ExecuteAsync(c, tx, "insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) select $1, resource_type, data_scope_id from iam.role_data_scopes where role_id = $2", cancellationToken, id, from).ConfigureAwait(false);
                await using (var rules = IdentityDb.Command(c, tx, "select resource_type, field_key, access from iam.field_policies where role_id = $1", from))
                {
                    var copiedRules = new List<(string Resource, string Field, string Access)>();
                    await using (var reader = await rules.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            copiedRules.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
                        }
                    }

                    foreach (var (resource, field, level) in copiedRules.Where(r => FieldRuleKeys.Exists(resources, r.Resource, r.Field))) // R-2681: not a rule for a field that is gone
                    {
                        await IdentityDb.ExecuteAsync(c, tx, """
                            insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
                            values ($1, $2, $3, $4, $5, $6, $7, $6, $7)
                            """, cancellationToken, Guid.CreateVersion7(now), id, resource, field, level, now, by).ConfigureAwait(false);
                    }
                }
            }

            await AccessDb.RaiseAsync(c, tx, AccessEvents.RoleCreated, "iam.role", id, by, now, new { code, copied_from = source, permissions = copied.Count }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(id);
        }, cancellationToken);
    }

    public Task<AccessResult> RenameAsync(Guid roleId, IReadOnlyDictionary<string, string>? name, IReadOnlyDictionary<string, string>? description, long? rowVersion, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageRoles, async (c, tx, now, by) =>
        {
            if (!HasText(name))
            {
                return AccessResult.Invalid(NameRequired);
            }

            if (rowVersion is null)
            {
                return AccessResult.Invalid(RowVersionRequired);
            }

            if (await AccessDb.LockRoleAsync(c, tx, roleId, cancellationToken).ConfigureAwait(false) is not { } role)
            {
                return AccessResult.NotFound;
            }

            if (role.RowVersion != rowVersion)
            {
                return AccessResult.Conflict(ConcurrencyConflict);
            }

            await IdentityDb.ExecuteAsync(c, tx, """
                update iam.roles set name_i18n = $2, description_i18n = $3, updated_at = $4, updated_by = $5, row_version = row_version + 1 where id = $1
                """, cancellationToken, roleId, Json(name!), description is null ? null : Json(description), now, by).ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, AccessEvents.RoleRenamed, "iam.role", roleId, by, now, new { code = role.Code, name }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(roleId);
        }, cancellationToken);

    public Task<AccessResult> ArchiveAsync(Guid roleId, string? reason, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageRoles, async (c, tx, now, by) =>
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            if (await AccessDb.LockRoleAsync(c, tx, roleId, cancellationToken).ConfigureAwait(false) is not { } role)
            {
                return AccessResult.NotFound;
            }

            if (ProtectedRoles.IsProtected(role.Code))
            {
                return AccessResult.Invalid(ProtectedRoles.ProtectedRole); // CR-024: the Tenant Admin role is never archived
            }

            var admins = await TenantAdminGuard.CountAsync(c, tx, Today(now), cancellationToken).ConfigureAwait(false);
            await IdentityDb.ExecuteAsync(c, tx, """
                update iam.roles set is_deleted = true, deleted_at = $2, deleted_by = $3, updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1
                """, cancellationToken, roleId, now, by).ConfigureAwait(false);
            if (await TenantAdminGuard.RemovedLastAsync(c, tx, admins, Today(now), cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.Invalid(TenantAdminGuard.LastAdmin);
            }

            await AccessDb.RaiseAsync(c, tx, AccessEvents.RoleArchived, "iam.role", roleId, by, now, new { code = role.Code, reason }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(roleId);
        }, cancellationToken);

    public Task<AccessResult> SetPermissionsAsync(Guid roleId, IReadOnlyList<string>? permissions, string? reason, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageRoles, async (c, tx, now, by) =>
        {
            if (permissions is null)
            {
                return AccessResult.Invalid(UnknownPermission);
            }

            // The gate before the role, as every path that gives a role takes them (review CR-210 L6: two orders could deadlock).
            await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock($1)", cancellationToken, SodStore.GateLock).ConfigureAwait(false);
            if (await AccessDb.LockRoleAsync(c, tx, roleId, cancellationToken).ConfigureAwait(false) is null)
            {
                return AccessResult.NotFound;
            }

            // Stored as what is added and removed, so a request approved later never undoes a change made meanwhile
            // (review S1.06 finding 7, CR-025).
            var wanted = permissions.Distinct(StringComparer.Ordinal).ToList();
            var current = await AccessDb.RolePermissionsAsync(c, tx, roleId, cancellationToken).ConfigureAwait(false);
            var change = new AccessChange
            {
                Kind = AccessChange.SetPermissions,
                RoleId = roleId,
                Added = wanted.Except(current, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
                Removed = current.Except(wanted, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
                Reason = reason,
            };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<AccessResult> SetDataScopesAsync(Guid roleId, IReadOnlyList<RoleScopeChange>? changes, string? reason, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageRoles, async (c, tx, now, by) =>
        {
            if (changes is not { Count: > 0 })
            {
                return AccessResult.Invalid(UnknownScope);
            }

            if (await AccessDb.LockRoleAsync(c, tx, roleId, cancellationToken).ConfigureAwait(false) is null)
            {
                return AccessResult.NotFound;
            }

            var change = new AccessChange { Kind = AccessChange.SetDataScopes, RoleId = roleId, Scopes = changes, Reason = reason };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<AccessResult> SetFieldPoliciesAsync(Guid roleId, IReadOnlyList<RoleFieldChange>? changes, string? reason, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageRoles, async (c, tx, now, by) =>
        {
            if (changes is not { Count: > 0 })
            {
                return AccessResult.Invalid(UnknownField);
            }

            if (await AccessDb.LockRoleAsync(c, tx, roleId, cancellationToken).ConfigureAwait(false) is null)
            {
                return AccessResult.NotFound;
            }

            var change = new AccessChange { Kind = AccessChange.SetFieldPolicies, RoleId = roleId, Fields = changes, Reason = reason };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public async Task<RoleSummary?> SummaryAsync(Guid roleId, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        string code, source;
        string? baseline;
        bool active;
        long rowVersion;
        Dictionary<string, string> name;
        await using (var command = IdentityDb.Command(c, tx, "select code, name_i18n::text, source, baseline_code, is_active, row_version from iam.roles where id = $1 and not is_deleted", roleId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            code = reader.GetString(0);
            name = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(1)) ?? [];
            source = reader.GetString(2);
            baseline = reader.IsDBNull(3) ? null : reader.GetString(3);
            active = reader.GetBoolean(4);
            rowVersion = reader.GetInt64(5);
        }

        var perms = await AccessDb.RolePermissionsAsync(c, tx, roleId, cancellationToken).ConfigureAwait(false);
        var scopes = new List<RoleScopeView>();
        await using (var command = IdentityDb.Command(c, tx, """
            select rds.resource_type, ds.id, ds.code, ds.kind from iam.role_data_scopes rds join iam.data_scopes ds on ds.id = rds.data_scope_id
            where rds.role_id = $1 order by rds.resource_type
            """, roleId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                scopes.Add(new RoleScopeView(reader.GetString(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3)));
            }
        }

        var fields = new List<RoleFieldView>();
        await using (var command = IdentityDb.Command(c, tx, "select resource_type, field_key, access from iam.field_policies where role_id = $1 order by resource_type, field_key", roleId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                fields.Add(new RoleFieldView(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            }
        }

        var users = await IdentityDb.ScalarAsync<long>(c, tx, """
            select count(distinct x.user_id) from (
                select ur.user_id from iam.user_roles ur where ur.role_id = $1 and ur.valid_from <= $2 and (ur.valid_to is null or ur.valid_to > $2)
                union
                select m.user_id from iam.user_group_roles gr
                join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
                join iam.user_group_members m on m.group_id = gr.group_id
                where gr.role_id = $1 and gr.valid_from <= $2 and (gr.valid_to is null or gr.valid_to > $2)
            ) x join iam.users u on u.id = x.user_id and not u.is_deleted
            """, cancellationToken, roleId, Today(clock.UtcNow)).ConfigureAwait(false);
        var privileged = await AccessDb.IsSensitiveRoleAsync(c, tx, roleId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new RoleSummary(roleId, code, name, source, baseline, active, rowVersion, privileged, perms, scopes, fields, (int)users);
    }

    public async Task<RoleComparison?> CompareAsync(Guid left, Guid right, CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var found = await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from iam.roles where id = any($1) and not is_deleted", cancellationToken, new[] { left, right }.Distinct().ToArray()).ConfigureAwait(false);
        if (found != (left == right ? 1 : 2))
        {
            return null;
        }

        var a = (await AccessDb.RolePermissionsAsync(c, tx, left, cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var b = (await AccessDb.RolePermissionsAsync(c, tx, right, cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new RoleComparison(left, right,
            a.Except(b).Order(StringComparer.Ordinal).ToList(),
            b.Except(a).Order(StringComparer.Ordinal).ToList(),
            a.Intersect(b).Order(StringComparer.Ordinal).ToList());
    }

    // ================================================================== shared machinery

    private delegate Task<AccessResult> Work(NpgsqlConnection c, NpgsqlTransaction tx, DateTimeOffset now, Guid by);

    /// <summary>
    /// Checks the coarse permission, runs the work in one transaction and commits only when the change was applied or
    /// stored for approval. Database refusals become conflict or validation answers (localization keys).
    /// </summary>
    private async Task<AccessResult> RunAsync(string permission, Work work, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(permission, cancellationToken).ConfigureAwait(false))
        {
            return AccessResult.Forbidden(Forbidden);
        }

        // Review S1.63c L7: the warnings and refusals of one change never answer another made through the same scoped service.
        _sodWarnings.Clear();
        _sodRefusals.Clear();
        var now = clock.UtcNow;
        var by = actor.UserId;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        AccessResult result;
        try
        {
            result = await work(c, tx, now, by).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UniqueViolation)
        {
            return AccessResult.Conflict(Duplicate);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.ExclusionViolation)
        {
            return AccessResult.Conflict(Overlap);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation)
        {
            return AccessResult.Invalid(ex.SqlState == PostgresErrorCodes.CheckViolation ? "errors.data.rule_violated" : "errors.data.reference_not_found");
        }

        if (result.Outcome is AccessOutcome.Done or AccessOutcome.Pending)
        {
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return WithWarnings(result);
        }

        if (result.Outcome is AccessOutcome.Forbidden && result.Error == Contracts.Access.SodCodes.ErrorConflict)
        {
            // Slice S1.63c: the refused change is rolled back, the refusal is recorded (R-832).
            await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
            await RecordSodRefusalsAsync(c, by, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Validates the change and the caller's right to grant it, then applies it or holds it for a second person.</summary>
    private async Task<AccessResult> ValidateThenSubmitAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        if (await ValidateAsync(c, tx, change, ct).ConfigureAwait(false) is { } invalid)
        {
            return invalid;
        }

        var grant = await CheckGrantsAsync(c, tx, change, by, lockGate: true, ct).ConfigureAwait(false);
        if (grant.Refused is { } refused)
        {
            return refused;
        }

        change = change with { GrantedUnheld = grant.Unheld };

        // Segregation of duties (slice S1.63c Build item 13): a block rule refuses a change that gives one person both sides; a warn rule is recorded.
        if (await SodGateAsync(c, tx, change, null, now, by, ct).ConfigureAwait(false) is { } conflict)
        {
            return conflict;
        }

        if (await NeedsSecondPersonAsync(c, tx, change, ct).ConfigureAwait(false))
        {
            return await NobodyMayGrantAsync(c, tx, change, by, now, ct).ConfigureAwait(false)
                ? AccessResult.Invalid(SecondPerson.Missing)
                : await SubmitAsync(c, tx, change, now, by, ct).ConfigureAwait(false);
        }

        return await ApplyAsync(c, tx, change, now, by, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the people who may decide for all companies all lack what a change of the whole customer gives: an approver needs it like the requester (ruling Q6), so nobody could decide it (R-2980).
    /// </summary>
    private async Task<bool> NobodyMayGrantAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid by, DateTimeOffset now, CancellationToken ct)
    {
        var gives = change.Kind is AccessChange.Assign or AccessChange.AssignGroup or AccessChange.AddMember;
        if ((!gives && change.Kind is not (AccessChange.SetPermissions or AccessChange.SetDataScopes or AccessChange.SetFieldPolicies))
            || await SecondPerson.NeededAsync(c, tx, change, Today(now), ct).ConfigureAwait(false) is not { } needed)
        {
            return false;
        }

        foreach (var other in await SecondPerson.OthersAsync(c, tx, by, needed, await SecondPerson.GainingAsync(c, tx, change, ct).ConfigureAwait(false), now, ct).ConfigureAwait(false))
        {
            var snapshot = await AccessSnapshot.LoadAsync(c, tx, other, Today(now), ct).ConfigureAwait(false);
            if (gives ? await MayGiveRolesAsync(c, tx, change, other, snapshot, ct).ConfigureAwait(false) : await MayChangeRoleAsync(c, tx, change, snapshot, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Checks the parts of a change that do not depend on who makes it (codes, resources, fields, dates).</summary>
    private async Task<AccessResult?> ValidateAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, CancellationToken ct)
    {
        switch (change.Kind)
        {
            case AccessChange.SetPermissions:
            {
                var current = await AccessDb.RolePermissionsAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false);
                var (added, removed) = change.PermissionDelta(current);
                var known = await IdentityDb.ScalarAsync<long>(c, tx, "select count(*) from iam.permissions where code = any($1) and retired_at is null", ct, (object)added.Distinct(StringComparer.Ordinal).ToArray()).ConfigureAwait(false); // (object): one array parameter, not a params list
                if (known != added.Distinct(StringComparer.Ordinal).Count())
                {
                    return AccessResult.Invalid(UnknownPermission);
                }

                // The protected Tenant Admin role keeps Manage Roles and Assign Roles (CR-024), also when a held change is approved.
                var role = await IdentityDb.ScalarAsync<string>(c, tx, "select code from iam.roles where id = $1", ct, change.RoleId).ConfigureAwait(false);
                var after = current.Concat(added).Except(removed, StringComparer.Ordinal).ToList();
                return role is not null && !ProtectedRoles.Keeps(role, after) ? AccessResult.Invalid(ProtectedRoles.MandatoryPermissionMissing) : null;
            }

            case AccessChange.SetSetting:
                return await ValidateSettingAsync(c, tx, change, ct).ConfigureAwait(false);

            case AccessChange.ActivateWorkflowVersion:
            {
                // Slice S1.10 ruling Q10: the draft is unchanged since the request and still passes every check.
                if (change.WorkflowVersionId is not { } versionId || change.WorkflowVersionRowVersion is not { } rowVersion)
                {
                    return AccessResult.Invalid("errors.data.invalid_request");
                }

                var workflow = services.GetRequiredService<Workflow.WorkflowAdministrationService>();
                return await workflow.ValidateActivationAsync(c, tx, versionId, rowVersion, ct).ConfigureAwait(false) is { } refused ? AccessResult.Invalid(refused) : null;
            }

            case AccessChange.SaveBankAccount:
            case AccessChange.DeleteBankAccount:
            {
                // Slice S1.14a: the account still exists and was not edited since the request was made.
                if (change.BankAccount is not { } bank)
                {
                    return AccessResult.Invalid(InvalidRequest);
                }

                return await Org.OrganizationAdministrationService.CheckHeldAsync(c, tx, bank, ct).ConfigureAwait(false) is { } stale
                    ? stale == ConcurrencyConflict ? AccessResult.Conflict(stale) : AccessResult.Invalid(stale)
                    : null;
            }

            case AccessChange.ChangeSetting:
                return await ValidateHeldSettingAsync(c, tx, change, ct).ConfigureAwait(false);

            case AccessChange.SodRuleChange:
                return await ValidateSodAsync(c, tx, change, ct).ConfigureAwait(false);

            case AccessChange.ChangeUserEmail:
                // S1.11b2 review finding 2 (CR-062): the address is still the one the request replaced, and the new one is free.
                return await IdentityEmailService.CheckHeldEmailChangeAsync(c, tx, change.UserId, change.Email, change.PreviousEmail, ct).ConfigureAwait(false) is { } problem
                    ? AccessResult.Invalid(problem)
                    : null;

            case AccessChange.SetDataScopes:
                foreach (var scope in change.Scopes!)
                {
                    if (scope.Resource != RoleRules.AnyResource && resources.Find(scope.Resource) is null)
                    {
                        return AccessResult.Invalid(UnknownResource);
                    }

                    if (scope.DataScopeId is { } id && !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.data_scopes where id = $1 and is_active)", ct, id).ConfigureAwait(false))
                    {
                        return AccessResult.Invalid(UnknownScope);
                    }
                }

                return null;
            case AccessChange.SetFieldPolicies:
                foreach (var field in change.Fields!)
                {
                    if (field.Access is { } level && !AccessLevels.Contains(level))
                    {
                        return AccessResult.Invalid(AccessInvalid);
                    }

                    if (FieldRuleKeys.Exists(resources, field.Resource, field.Field))
                    {
                        continue;
                    }

                    // R-2681: a rule the role still has for a field that is gone may be taken away, never set.
                    if (field.Access is null && await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.field_policies where role_id = $1 and resource_type = $2 and field_key = $3)", ct,
                            change.RoleId!.Value, field.Resource, field.Field).ConfigureAwait(false))
                    {
                        continue;
                    }

                    return AccessResult.Invalid(field.Resource != RoleRules.AnyResource && resources.Find(field.Resource) is null ? UnknownResource : UnknownField);
                }

                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// "Nobody can grant what they do not hold" (spec 02 BR), applied to the requester and again to the approver: every
    /// permission the change grants must be held by the caller; a data scope can only be set for a resource the caller
    /// may read (for <c>*</c>: only by someone holding every permission of the role); a field rule can only open a field
    /// as far as the caller's own access to it. "Holding" a permission means for the same companies and records (CR-210) and with
    /// at least the same fields shown there (slice S1.84b, R-2290). A change of a role is judged for its requester again at the approval,
    /// whose own access may have ended meanwhile (R-2292). Giving a role to a person or a group has the one exception of CR-210
    /// (<see cref="AdministratorMayGiveAsync"/>); <c>Unheld</c> says that the change needed it.
    /// </summary>
    private async Task<(AccessResult? Refused, bool Unheld)> CheckGrantsAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid requester, bool lockGate, CancellationToken ct)
    {
        if (change.Kind is AccessChange.Assign or AccessChange.AssignGroup or AccessChange.AddMember)
        {
            return await CheckGivenRolesAsync(c, tx, change, requester, lockGate, ct).ConfigureAwait(false);
        }

        if (change.Kind is not (AccessChange.SetPermissions or AccessChange.SetDataScopes or AccessChange.SetFieldPolicies))
        {
            return (null, false); // gives no permission, record or field
        }

        var asker = requester == actor.UserId ? null : await AccessSnapshot.LoadAsync(c, tx, requester, Today(clock.UtcNow), ct).ConfigureAwait(false);
        return await MayChangeRoleAsync(c, tx, change, null, ct).ConfigureAwait(false)
            && (asker is null || await MayChangeRoleAsync(c, tx, change, asker, ct).ConfigureAwait(false))
            ? (null, false)
            : (AccessResult.Forbidden(CannotGrantUnheld), false);
    }

    /// <summary>Whether the caller, or the person who asked for the change (<paramref name="asker"/>), holds everything a change of a role's permissions, data scopes or field rules opens.</summary>
    private async Task<bool> MayChangeRoleAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, AccessSnapshot? asker, CancellationToken ct)
    {
        var granted = await GrantedPermissionsAsync(c, tx, change, ct).ConfigureAwait(false);
        if (asker is null ? await FirstUnheldAsync(granted, ct).ConfigureAwait(false) is not null : !granted.All(asker.Holds))
        {
            return false;
        }

        if (change.Kind != AccessChange.SetFieldPolicies)
        {
            return await CoversRoleChangeAsync(c, tx, change, granted, asker, ct).ConfigureAwait(false);
        }

        foreach (var field in change.Fields!)
        {
            var wanted = field.Access is { } a ? AccessSnapshot.ParseLevel(a) : DefaultLevel(field.Field);
            foreach (var (resource, key) in AffectedFields(field))
            {
                var mine = asker is null
                    ? await fieldAccess.ForAsync(resource.Fields, "read", null, ct).ConfigureAwait(false)
                    : AccessEngine.Merge(resource.Fields, asker.Granting(resource.Resource + ".read").Select(g => g.Role).Distinct().ToList());
                if (wanted > mine.Of(key))
                {
                    return false;
                }
            }
        }

        return await CoversFieldChangeAsync(c, tx, change, asker, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What a change of a role's field rules opens, permission by permission, is open to the caller for all companies and at least the role's records (slice S1.84b, R-2290):
    /// the check above looks at all the caller's roles together, so the open fields of their own record would have opened everybody's (R-2140).
    /// </summary>
    private async Task<bool> CoversFieldChangeAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, AccessSnapshot? asker, CancellationToken ct)
    {
        var before = await GivesAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false);
        var after = new RoleRules();
        foreach (var (key, level) in before.Rules.Fields)
        {
            after.Fields[key] = level;
        }

        foreach (var field in change.Fields!)
        {
            if (field.Access is { } level)
            {
                after.Fields[(field.Resource, field.Field)] = AccessSnapshot.ParseLevel(level);
            }
            else
            {
                after.Fields.Remove((field.Resource, field.Field));
            }
        }

        foreach (var permission in await AccessDb.RolePermissionsAsync(c, tx, change.RoleId.Value, ct).ConfigureAwait(false))
        {
            var resource = AccessDb.ResourceOf(permission);
            var opened = FieldsShown(resource, after, before.CustomKeys).Where(f => f.Level > before.Rules.FieldLevel(resource, f.Field)).ToList();
            if (opened.Count > 0 && !await CoversReachAsync(asker, permission, ScopeOf(permission, before.Scopes), null, opened, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>What a role gives beside its permissions: its data scopes, its field rules and the custom fields some role has a rule of its own for.</summary>
    private sealed record RoleGives(Dictionary<string, (string Kind, string Definition)> Scopes, RoleRules Rules, ILookup<string, string> CustomKeys);

    private static async Task<RoleGives> GivesAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid role, CancellationToken ct) =>
        new(await AccessDb.RoleScopesAsync(c, tx, role, ct).ConfigureAwait(false), await AccessDb.RoleFieldRulesAsync(c, tx, role, ct).ConfigureAwait(false),
            await AccessDb.CustomFieldRulesAsync(c, tx, ct).ConfigureAwait(false));

    /// <summary>The fields of a resource a role with these rules shows, masked ones included, generated and hand-written (<see cref="ResourceCatalog.FieldsOf"/>), and each custom field that may have a rule or class of its own.</summary>
    private IEnumerable<FieldReach> FieldsShown(string resource, RoleRules rules, ILookup<string, string> customKeys)
    {
        var overlay = FieldClassOverlay.Current;
        var custom = customKeys[resource].Concat(overlay?.CustomKeys(resource) ?? []).Distinct(StringComparer.Ordinal).Select(key => new FieldInfo(key, key, overlay?.ClassOf(resource, key)));
        return resources.FieldsOf(resource).Concat(custom).Select(f => new FieldReach(f, rules.FieldLevel(resource, f))).Where(f => f.Level > FieldAccessLevel.Hidden);
    }

    private async ValueTask<bool> CoversReachAsync(AccessSnapshot? asker, string permission, (string Kind, string Definition)? scope, Guid? company, IReadOnlyCollection<FieldReach> fields, CancellationToken ct) =>
        asker is null
            ? await caller.CoversReachAsync(permission, company, scope?.Kind, scope?.Definition, fields, ct).ConfigureAwait(false)
            : asker.CoversReach(permission, company, scope?.Kind, scope?.Definition, fields);

    /// <summary>
    /// Every role the change gives to a person or a group is one whose permissions the caller holds, or one a tenant administrator
    /// may give without holding them (CR-210). At an approval that gives the requester something, the requester's own access is judged again as well,
    /// whatever the approver holds: the group or the role may have gained more since they asked. The gate's lock keeps a group's roles and members from changing at the same moment.
    /// </summary>
    private async Task<(AccessResult? Refused, bool Unheld)> CheckGivenRolesAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid requester, bool lockGate, CancellationToken ct)
    {
        if (lockGate)
        {
            await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock($1)", ct, SodStore.GateLock).ConfigureAwait(false);
        }

        var given = await GivenRolesAsync(c, tx, change, ct).ConfigureAwait(false);
        var asker = requester != actor.UserId && await GainsAsync(c, tx, change, requester, ct).ConfigureAwait(false)
            ? await AccessSnapshot.LoadAsync(c, tx, requester, Today(clock.UtcNow), ct).ConfigureAwait(false)
            : null;
        var unheld = false;
        foreach (var (role, company) in given)
        {
            var permissionsGiven = await AccessDb.RolePermissionsAsync(c, tx, role, ct).ConfigureAwait(false);
            var gives = await GivesAsync(c, tx, role, ct).ConfigureAwait(false);
            if (asker is not null && !await CoversAsync(asker, permissionsGiven, gives, company, ct).ConfigureAwait(false))
            {
                return (AccessResult.Forbidden(CannotGrantUnheld), false); // nobody comes to hold more through their own request (review CR-210 H1, N1)
            }

            if (await CoversAsync(null, permissionsGiven, gives, company, ct).ConfigureAwait(false))
            {
                continue;
            }

            if (!await AdministratorMayGiveAsync(c, tx, change, role, company, actor.UserId, ct).ConfigureAwait(false))
            {
                // Refused either way; somebody who holds the permissions but gives roles for another company only is told that (ruling A).
                var otherCompany = change.Kind != AccessChange.AddMember
                    && await FirstUnheldAsync(permissionsGiven, ct).ConfigureAwait(false) is null
                    && !await caller.CoversCompanyAsync(AccessControlPermissions.AssignRoles, company, ct).ConfigureAwait(false);
                return (AccessResult.Forbidden(otherCompany ? CompanyNotCovered : CannotGrantUnheld), false);
            }

            unheld = true;
        }

        return (null, unheld);
    }

    /// <summary>The roles a change gives, each with its company: the one named, or those of the group joined.</summary>
    private async Task<IReadOnlyList<(Guid Role, Guid? Company)>> GivenRolesAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, CancellationToken ct) =>
        change.Kind == AccessChange.AddMember
            ? [.. (await SodStore.GroupRolesAsync(c, tx, change.GroupId!.Value, Today(clock.UtcNow), ct).ConfigureAwait(false)).Select(r => (r.RoleId, r.CompanyId)).Distinct()]
            : [(change.RoleId!.Value, change.CompanyId)];

    /// <summary>Whether another person could give these roles, by the two rules of <see cref="CheckGivenRolesAsync"/>.</summary>
    private async Task<bool> MayGiveRolesAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid person, AccessSnapshot snapshot, CancellationToken ct)
    {
        foreach (var (role, company) in await GivenRolesAsync(c, tx, change, ct).ConfigureAwait(false))
        {
            var gives = await GivesAsync(c, tx, role, ct).ConfigureAwait(false);
            if (!await CoversAsync(snapshot, await AccessDb.RolePermissionsAsync(c, tx, role, ct).ConfigureAwait(false), gives, company, ct).ConfigureAwait(false)
                && !await AdministratorMayGiveAsync(c, tx, change, role, company, person, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The exception to "nobody can grant what they do not hold" (CR-210, product owner 2026-12-24): the tenant administrator holds no
    /// permission of a business module (D-10, S1.06 Q2), so without it nobody in a new customer could give the first HR or payroll role.
    /// All of these must be true, for the requester and again for the approver:
    /// <list type="bullet">
    /// <item>the caller holds the protected Tenant Admin role today, directly or through a group, for the company of the role given
    /// (or for all companies); holding <c>iam.roles.assign</c> through another role is not enough;</item>
    /// <item>the role is a standard role shipped with the product: a role the customer or a pack made still needs its permissions held;</item>
    /// <item>the caller does not gain it: not the person it is given to, nor a member of the group it is given to.</item>
    /// </list>
    /// A sensitive role given this way always waits for a second person (<see cref="NeedsSecondPersonAsync"/>). Permissions, data scopes and
    /// field rules of a role are outside the exception.
    /// </summary>
    private async Task<bool> AdministratorMayGiveAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid role, Guid? company, Guid me, CancellationToken ct)
    {
        if (await GainsAsync(c, tx, change, me, ct).ConfigureAwait(false))
        {
            return false;
        }

        return await IdentityDb.ScalarAsync<bool>(c, tx, $"""
            select exists (select 1 from iam.roles where id = $1 and source = 'module' and is_active and not is_deleted)
               and exists (
                select 1 from (
                    select ur.role_id, ur.company_id from iam.user_roles ur
                    where ur.user_id = $2 and ur.valid_from <= $4 and (ur.valid_to is null or ur.valid_to > $4)
                    union all
                    select gr.role_id, gr.company_id from iam.user_group_roles gr
                    join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
                    join iam.user_group_members m on m.group_id = gr.group_id and m.user_id = $2
                    where gr.valid_from <= $4 and (gr.valid_to is null or gr.valid_to > $4)
                ) mine
                join iam.roles r on r.id = mine.role_id and lower(r.code) = lower($5) and r.is_active and not r.is_deleted
                where mine.company_id is null or mine.company_id = coalesce($3::uuid, {AccessDb.SoleCompanySql}))
            """, ct, role, me, company, Today(clock.UtcNow), ProtectedRoles.TenantAdmin).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the caller (or <paramref name="asker"/>) holds every one of these permissions at least as widely as the role gives them: for the company, over at
    /// least the same records (review CR-210 H2, M1) and with at least the same fields shown (slice S1.84b, R-2290). An administrator holding the employee role may read
    /// their own record; that is not "holding" everybody's. One whose role masks personal fields does not hold a role that shows them.
    /// </summary>
    private async Task<bool> CoversAsync(AccessSnapshot? asker, IEnumerable<string> codes, RoleGives gives, Guid? company, CancellationToken ct)
    {
        foreach (var code in codes)
        {
            var fields = FieldsShown(AccessDb.ResourceOf(code), gives.Rules, gives.CustomKeys).ToList();
            if (!await CoversReachAsync(asker, code, ScopeOf(code, gives.Scopes), company, fields, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The scope a role gives a permission: the one of its resource, else the one for every resource, else none (no record).</summary>
    private static (string Kind, string Definition)? ScopeOf(string permission, Dictionary<string, (string Kind, string Definition)> scopes) =>
        scopes.TryGetValue(AccessDb.ResourceOf(permission), out var own) ? own : scopes.TryGetValue(RoleRules.AnyResource, out var any) ? any : null;

    /// <summary>
    /// A change of a role's permissions or data scopes opens no record the caller's own access does not cover, in either order: permissions added to a role with a
    /// wide scope, or a wider scope for permissions it has. A role belongs to the whole customer and may be given for any company, so the caller's access must be for
    /// all companies (review CR-210 N2).
    /// </summary>
    private async Task<bool> CoversRoleChangeAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, IReadOnlyList<string> added, AccessSnapshot? asker, CancellationToken ct)
    {
        var gives = await GivesAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false);
        var scopes = gives.Scopes;
        if (change.Kind == AccessChange.SetPermissions)
        {
            return await CoversAsync(asker, added, gives, null, ct).ConfigureAwait(false);
        }

        foreach (var scope in change.Scopes!)
        {
            if (scope.DataScopeId is not { } id)
            {
                scopes.Remove(scope.Resource); // the resource then follows the role's scope for every resource, if it has one
                continue;
            }

            await using var command = IdentityDb.Command(c, tx, "select kind, definition::text from iam.data_scopes where id = $1", id);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                scopes[scope.Resource] = (reader.GetString(0), reader.GetString(1));
            }
        }

        var touched = change.Scopes!.Select(s => s.Resource).ToHashSet(StringComparer.Ordinal);
        var affected = (await AccessDb.RolePermissionsAsync(c, tx, change.RoleId.Value, ct).ConfigureAwait(false))
            .Where(p => AccessDb.ResourceOf(p) is var r && (touched.Contains(r) || (touched.Contains(RoleRules.AnyResource) && !scopes.ContainsKey(r))));
        return await CoversAsync(asker, affected, gives, null, ct).ConfigureAwait(false);
    }

    /// <summary>Whether this person gains the role given: they are the person it is given to, or a member of the group it is given to.</summary>
    private static async Task<bool> GainsAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid user, CancellationToken ct) =>
        change.Kind == AccessChange.AssignGroup
            ? await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.user_group_members where group_id = $1 and user_id = $2)", ct, change.GroupId, user).ConfigureAwait(false)
            : change.UserId == user;

    /// <summary>The permissions a change of a role adds to it: what the requester and the approver must hold themselves (roles given: <see cref="CheckGivenRolesAsync"/>).</summary>
    private static async Task<IReadOnlyList<string>> GrantedPermissionsAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, CancellationToken ct)
    {
        switch (change.Kind)
        {
            case AccessChange.SetPermissions:
            {
                var current = await AccessDb.RolePermissionsAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false);
                return change.PermissionDelta(current).Added;
            }

            case AccessChange.SetDataScopes:
            case AccessChange.SetFieldPolicies:
            {
                var resourcesTouched = (change.Scopes?.Select(s => s.Resource) ?? change.Fields!.Select(f => f.Resource)).Distinct(StringComparer.Ordinal).ToList();
                var list = resourcesTouched.Where(r => r != RoleRules.AnyResource).Select(r => r + ".read").ToList();
                if (change.Kind == AccessChange.SetDataScopes && resourcesTouched.Contains(RoleRules.AnyResource))
                {
                    list.AddRange(await AccessDb.RolePermissionsAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false));
                }

                return list;
            }

            default:
                return [];
        }
    }

    private async Task<string?> FirstUnheldAsync(IEnumerable<string> codes, CancellationToken ct)
    {
        foreach (var code in codes)
        {
            if (!await caller.HoldsAsync(code, ct).ConfigureAwait(false))
            {
                return code;
            }
        }

        return null;
    }

    /// <summary>Removing a rule returns the field to its default: salary hidden (never wider), anything else editable.</summary>
    private static FieldAccessLevel DefaultLevel(string field) =>
        field == RoleRules.ClassPrefix + "salary" ? FieldAccessLevel.Hidden : FieldAccessLevel.Editable;

    /// <summary>The concrete fields a field rule reaches: one field, a class on one resource, or a class on every resource.</summary>
    private IEnumerable<(ResourceAccess Resource, string Key)> AffectedFields(RoleFieldChange change)
    {
        var targets = change.Resource == RoleRules.AnyResource ? resources.All : resources.Find(change.Resource) is { } one ? [one] : [];
        foreach (var resource in targets)
        {
            if (change.Field.StartsWith(RoleRules.ClassPrefix, StringComparison.Ordinal))
            {
                var fieldClass = change.Field[RoleRules.ClassPrefix.Length..];
                foreach (var field in resource.Fields.Fields.Where(f => f.FieldClass == fieldClass))
                {
                    yield return (resource, field.Key);
                }
            }
            else if (FieldRuleKeys.Exists(resources, resource.Resource, change.Field))
            {
                yield return (resource, change.Field); // a rule for a field that is gone affects nothing (R-2681)
            }
        }
    }

    /// <summary>
    /// Maker-checker applies when the setting is on and the change concerns a role holding a sensitive permission (before or after). A sensitive role a
    /// tenant administrator gives without holding it (CR-210) waits for a second person whatever the setting says, and so does a right a module names in
    /// <see cref="SecondPersonPermissions"/> (G35, R-3948).
    /// </summary>
    private async Task<bool> NeedsSecondPersonAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, CancellationToken ct)
    {
        if (await GivesFixedSecondPersonRightAsync(c, tx, change, ct).ConfigureAwait(false))
        {
            return true;
        }

        if (!change.GrantedUnheld && !await AccessDb.SettingOnAsync(c, tx, IdentitySettings.MakerCheckerSensitiveRoles, ct).ConfigureAwait(false))
        {
            return false;
        }

        if (change.Kind is AccessChange.SodRuleChange)
        {
            return true; // slice S1.63c Build item 16: a segregation-of-duties rule is a privileged change
        }

        if (change.Kind is AccessChange.AddMember or AccessChange.RemoveMember)
        {
            foreach (var role in await GroupRolesAsync(c, tx, change.GroupId!.Value, ct).ConfigureAwait(false))
            {
                if (await AccessDb.IsSensitiveRoleAsync(c, tx, role, ct).ConfigureAwait(false))
                {
                    return true;
                }
            }

            return false;
        }

        if (await AccessDb.IsSensitiveRoleAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false))
        {
            return true;
        }

        if (change.Kind != AccessChange.SetPermissions)
        {
            return false;
        }

        var added = change.PermissionDelta(await AccessDb.RolePermissionsAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false)).Added;
        return await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.permissions where code = any($1) and is_sensitive and retired_at is null)", ct, (object)added.ToArray()).ConfigureAwait(false);
    }

    /// <summary>Whether the change gives somebody a right of <see cref="SecondPersonPermissions"/>. Taking one away never waits for it.</summary>
    private async Task<bool> GivesFixedSecondPersonRightAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, CancellationToken ct)
    {
        var codes = services.GetServices<SecondPersonPermissions>().SelectMany(p => p.Codes).ToHashSet(StringComparer.Ordinal);
        if (codes.Count == 0)
        {
            return false;
        }

        if (change.Kind == AccessChange.SetPermissions)
        {
            return change.PermissionDelta(await AccessDb.RolePermissionsAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false)).Added.Any(codes.Contains);
        }

        if (change.Kind is not (AccessChange.Assign or AccessChange.AssignGroup or AccessChange.AddMember))
        {
            return false;
        }

        foreach (var (role, _) in await GivenRolesAsync(c, tx, change, ct).ConfigureAwait(false))
        {
            if ((await AccessDb.RolePermissionsAsync(c, tx, role, ct).ConfigureAwait(false)).Any(codes.Contains))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Roles a group gives today or later (assignments not yet ended).</summary>
    private async Task<List<Guid>> GroupRolesAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid groupId, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select distinct role_id from iam.user_group_roles where group_id = $1 and (valid_to is null or valid_to > $2)", groupId, Today(clock.UtcNow));
        return await AccessDb.IdsAsync(command, ct).ConfigureAwait(false);
    }

    private static JsonPayload Json(IReadOnlyDictionary<string, string> value) => new(JsonSerializer.Serialize(value));

    private static bool HasText(IReadOnlyDictionary<string, string>? text) => text is not null && text.Values.Any(v => !string.IsNullOrWhiteSpace(v));

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();
}
