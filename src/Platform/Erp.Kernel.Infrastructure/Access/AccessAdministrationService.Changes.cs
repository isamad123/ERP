using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>Applying changes, assignments, groups and maker-checker (slice S1.06 build items 4, 8 and 9).</summary>
public sealed partial class AccessAdministrationService
{
    // ================================================================== maker-checker (FR-KRN-IAM-14)

    /// <summary>Stores the change as a pending request instead of applying it (ruling Q6).</summary>
    private static async Task<AccessResult> SubmitAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        if (await SecondPerson.NeededAsync(c, tx, change, Today(now), ct).ConfigureAwait(false) is { } needed
            && (await SecondPerson.OthersAsync(c, tx, by, needed, await SecondPerson.GainingAsync(c, tx, change, ct).ConfigureAwait(false), now, ct,
                change.Kind is AccessChange.SetSetting or AccessChange.AuthenticatorOff ? await SecondPerson.SinceAsync(c, tx, now, ct).ConfigureAwait(false) : null).ConfigureAwait(false)).Count == 0)
        {
            return AccessResult.Invalid(SecondPerson.Missing); // nobody could decide it: refused now, never left waiting (R-2980; a security setting waits for whoever could a short while ago, R-3773)
        }

        var (type, subject) = change.Subject();
        var id = Guid.CreateVersion7(now);
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into iam.maker_checker_requests (id, action_type, subject_type, subject_id, payload, requested_by, status, reason, created_at, created_by, updated_at, updated_by)
            values ($1, $2, $3, $4, $5, $6, 'pending', $7, $8, $6, $8, $6)
            """, ct, id, change.Kind, type, subject, new JsonPayload(change.ToJson()), by, change.Reason, now).ConfigureAwait(false);
        await AccessDb.RaiseAsync(c, tx, AccessEvents.ChangeRequested, "iam.maker_checker_request", id, by, now, new { action = change.Kind, subject_type = type, subject_id = subject }, ct).ConfigureAwait(false);
        return AccessResult.Pending(id);
    }

    /// <summary>Holds a change built by another kernel service for a second person (slice S1.10: route activation).</summary>
    internal static Task<AccessResult> SubmitChangeAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct) =>
        SubmitAsync(c, tx, change, now, by, ct);

    public async Task<AccessResult> ApproveAsync(Guid requestId, string? reason, CancellationToken cancellationToken)
    {
        await ExpireOldRequestsAsync(cancellationToken).ConfigureAwait(false);
        if (await HeldHandlerOfRequestAsync(requestId, cancellationToken).ConfigureAwait(false) is { } handler)
        {
            return await DecideHeldAsync(handler, requestId, reason, approve: true, cancellationToken).ConfigureAwait(false); // a module's change (S1.20a)
        }

        var result = await RunAsync(AccessControlPermissions.ApproveChanges, async (c, tx, now, by) =>
        {
            if (await LockRequestAsync(c, tx, requestId, cancellationToken).ConfigureAwait(false) is not { } request)
            {
                return AccessResult.NotFound;
            }

            if (request.Status != "pending")
            {
                return AccessResult.Invalid(request.Status == "expired" ? Expired : NotPending);
            }

            if (request.RequestedBy == by)
            {
                return AccessResult.Forbidden(OwnRequest); // nobody approves their own request (FR-XM-32; also a database check)
            }

            AccessChange change;
            try
            {
                change = AccessChange.FromJson(request.Payload);
            }
            catch (System.Text.Json.JsonException)
            {
                return AccessResult.Invalid("errors.data.invalid_request"); // a request not written by these services
            }

            if (await ValidateAsync(c, tx, change, cancellationToken).ConfigureAwait(false) is { } invalid)
            {
                return invalid;
            }

            // The approver needs every permission the change grants, like the requester (ruling Q6), or is a tenant administrator giving a standard role (CR-210).
            var grant = await CheckGrantsAsync(c, tx, change, request.RequestedBy, lockGate: true, cancellationToken).ConfigureAwait(false);
            if (grant.Refused is { } refused)
            {
                return refused;
            }

            change = change with { GrantedUnheld = change.GrantedUnheld || grant.Unheld };

            if (await ApproverProblemAsync(c, tx, change, by, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                return problem;
            }

            // Segregation of duties (slice S1.63c): the change is checked again on today's state, and approving it is itself a decision (R-831, R-832).
            if (await SodGateAsync(c, tx, change, requestId, now, by, cancellationToken).ConfigureAwait(false) is { } conflict)
            {
                return conflict;
            }

            if (await SodApprovalAsync(c, tx, by, request.ActionType, request.SubjectId, cancellationToken).ConfigureAwait(false) is { } decision)
            {
                return decision;
            }

            var applied = change.Kind == AccessChange.ChangeUserEmail
                ? await IdentityEmailService.ApplyHeldEmailChangeAsync(c, tx, services.GetRequiredService<Notifications.NotificationCatalog>(), change.UserId!.Value, change.Email!,
                    change.PreviousEmail!, change.Reason, now, by, cancellationToken).ConfigureAwait(false)
                : await ApplyAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
            if (applied.Outcome != AccessOutcome.Done)
            {
                return applied;
            }

            if (change.Kind == AccessChange.Assign && applied.Id is { } assignment)
            {
                // FR-KRN-IAM-16 (slice S1.63c): a held assignment names who asked for it and who approved it.
                // Review S1.63c L9: the row's version moves, and the approval event below names the assignment, the requester and (as actor) the approver.
                await IdentityDb.ExecuteAsync(c, tx, """
                    update iam.user_roles set created_by = $2, approved_by = $3, updated_at = $4, updated_by = $3, row_version = row_version + 1 where id = $1
                    """, cancellationToken, assignment, request.RequestedBy, by, now).ConfigureAwait(false);
            }

            await IdentityDb.ExecuteAsync(c, tx, """
                update iam.maker_checker_requests set status = 'approved', decided_by = $2, decided_at = $3, reason = $4, updated_at = $3, updated_by = $2,
                    row_version = row_version + 1 where id = $1
                """, cancellationToken, requestId, by, now, reason).ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, AccessEvents.ChangeApproved, "iam.maker_checker_request", requestId, by, now, new { action = change.Kind, requested_by = request.RequestedBy, reason, applied_id = applied.Id }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(applied.Id ?? requestId);
        }, cancellationToken).ConfigureAwait(false);
        SettingsChanged(result);
        return result;
    }

    public async Task<AccessResult> RejectAsync(Guid requestId, string? reason, CancellationToken cancellationToken)
    {
        await ExpireOldRequestsAsync(cancellationToken).ConfigureAwait(false);
        if (await HeldHandlerOfRequestAsync(requestId, cancellationToken).ConfigureAwait(false) is { } handler)
        {
            return await DecideHeldAsync(handler, requestId, reason, approve: false, cancellationToken).ConfigureAwait(false); // a module's change (S1.20a)
        }

        return await RunAsync(AccessControlPermissions.ApproveChanges, async (c, tx, now, by) =>
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            if (await LockRequestAsync(c, tx, requestId, cancellationToken).ConfigureAwait(false) is not { } request)
            {
                return AccessResult.NotFound;
            }

            if (request.Status != "pending")
            {
                return AccessResult.Invalid(request.Status == "expired" ? Expired : NotPending);
            }

            if (request.RequestedBy == by)
            {
                return AccessResult.Forbidden(OwnRequest);
            }

            if (AccessChange.TryFromJson(request.Payload) is { } change && !await MayDecideForAsync(c, tx, change, allCompanies: false, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.Forbidden(CompanyNotCovered);
            }

            await IdentityDb.ExecuteAsync(c, tx, """
                update iam.maker_checker_requests set status = 'rejected', decided_by = $2, decided_at = $3, reason = $4, updated_at = $3, updated_by = $2,
                    row_version = row_version + 1 where id = $1
                """, cancellationToken, requestId, by, now, reason).ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, AccessEvents.ChangeRejected, "iam.maker_checker_request", requestId, by, now, new { action = request.ActionType, requested_by = request.RequestedBy, reason }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(requestId);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the right to decide changes counts for the company this change is about (R-2605). One that counts for all companies, or belongs to the whole customer (S1.94, R-2860), needs the
    /// right for all of them to be decided, and is shown (<paramref name="allCompanies"/>) to every approver. A change of an account needs the right for every company its roles reach (R-2982).
    /// </summary>
    private async Task<bool> MayDecideForAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, bool allCompanies, CancellationToken ct)
    {
        if (change is { Kind: AccessChange.ChangeUserEmail or AccessChange.AuthenticatorOff, UserId: { } account })
        {
            var reach = await AccountReach.OfAsync(c, tx, account, Today(clock.UtcNow), ct).ConfigureAwait(false);
            return (reach.All && allCompanies)
                || await PeopleReach.SeesAsync(c, tx, caller, AccessControlPermissions.ApproveChanges, account, actor.UserId, Today(clock.UtcNow), ct).ConfigureAwait(false)
                && await reach.CoveredByAsync(caller, AccessControlPermissions.ApproveChanges, ct).ConfigureAwait(false);
        }

        var (named, company) = change.Kind switch
        {
            AccessChange.Assign or AccessChange.AssignGroup or AccessChange.EndAssignment or AccessChange.EndGroupRole => (true, change.CompanyId),
            AccessChange.ChangeSetting => (true, change.SettingLayer == "company" ? change.SettingScopeId : null),
            AccessChange.SaveBankAccount or AccessChange.DeleteBankAccount => (change.BankAccount is not null, change.BankAccount?.CompanyId),
            _ => (true, (Guid?)null), // roles, groups, routes, rules and access settings belong to the whole customer (S1.94, R-2860)
        };
        return !named || (company is null && allCompanies) || await caller.CoversCompanyAsync(AccessControlPermissions.ApproveChanges, company, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Review S1.06 finding 6 (CR-025): an approver of an assignment change must cover its company, like the requester
    /// (ruling A), and nobody approves a change that gives themselves a role (FR-XM-32: no approval of one's own gain).
    /// </summary>
    private async Task<AccessResult?> ApproverProblemAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid approver, CancellationToken ct)
    {
        // First of all the right to decide itself, for the company of the change (R-2605): the list, the approval and the rejection follow this one rule.
        if (!await MayDecideForAsync(c, tx, change, allCompanies: false, ct).ConfigureAwait(false))
        {
            return AccessResult.Forbidden(CompanyNotCovered);
        }

        if (change.Kind is AccessChange.Assign or AccessChange.AssignGroup or AccessChange.EndAssignment or AccessChange.EndGroupRole
            && !await caller.CoversCompanyAsync(AccessControlPermissions.AssignRoles, change.CompanyId, ct).ConfigureAwait(false))
        {
            return AccessResult.Forbidden(CompanyNotCovered);
        }

        // A held setting change (slice S1.09a): the approver must be allowed to make the change themselves, for the company
        // of a company-layer value or for all companies otherwise (ruling Q16).
        if (change.Kind is AccessChange.ChangeSetting or AccessChange.SetSetting
            && !await caller.CoversCompanyAsync(Contracts.Settings.SettingsPermissions.Update, change.SettingLayer == "company" ? change.SettingScopeId : null, ct).ConfigureAwait(false))
        {
            return AccessResult.Forbidden(CompanyNotCovered);
        }

        // A held route activation (slice S1.10 ruling Q10): the approver must be allowed to activate routes themselves.
        if (change.Kind is AccessChange.ActivateWorkflowVersion
            && !await caller.CoversCompanyAsync(Contracts.Workflow.WorkflowPermissions.RoutesUpdate, null, ct).ConfigureAwait(false))
        {
            return AccessResult.Forbidden(Forbidden);
        }

        // A held bank account change (slice S1.14a): the approver may make the change themselves for that company.
        if (change.Kind is AccessChange.SaveBankAccount or AccessChange.DeleteBankAccount && change.BankAccount is { } bank)
        {
            var permission = change.Kind == AccessChange.DeleteBankAccount ? "org.company_bank_accounts.delete" : bank.Operation == "create" ? "org.company_bank_accounts.create" : "org.company_bank_accounts.update";
            if (!await caller.CoversCompanyAsync(permission, bank.CompanyId, ct).ConfigureAwait(false))
            {
                return AccessResult.Forbidden(CompanyNotCovered);
            }
        }

        // A held segregation-of-duties rule (slice S1.63c Build item 16): the approver may change the rules themselves.
        if (change.Kind is AccessChange.SodRuleChange && !await permissions.HasPermissionAsync(Contracts.Access.SodPermissions.Manage, ct).ConfigureAwait(false))
        {
            return AccessResult.Forbidden(Forbidden);
        }

        // A held e-mail change (S1.11b2 review finding 2, CR-062) or an unticked box (G28, R-3452): the approver may make the change themselves.
        if (change is { Kind: AccessChange.ChangeUserEmail or AccessChange.AuthenticatorOff, UserId: { } account })
        {
            var needed = change.Kind == AccessChange.ChangeUserEmail ? Contracts.Identity.IdentityPermissions.ChangeEmail : Contracts.Identity.IdentityPermissions.ResetMfa;
            if (!await permissions.HasPermissionAsync(needed, ct).ConfigureAwait(false))
            {
                return AccessResult.Forbidden(Forbidden);
            }

            if (!await (await AccountReach.OfAsync(c, tx, account, Today(clock.UtcNow), ct).ConfigureAwait(false)).CoveredByAsync(caller, needed, ct).ConfigureAwait(false))
            {
                return AccessResult.Forbidden(AccountReach.NotCovered); // R-2982
            }
        }

        var ownGain = change.Kind switch
        {
            AccessChange.Assign or AccessChange.AddMember or AccessChange.ChangeUserEmail or AccessChange.AuthenticatorOff => change.UserId == approver,
            AccessChange.AssignGroup => await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.user_group_members where group_id = $1 and user_id = $2)", ct, change.GroupId, approver).ConfigureAwait(false),
            _ => false,
        };
        return ownGain ? AccessResult.Forbidden(OwnGain) : null;
    }

    private sealed record PendingRequest(string ActionType, string Status, Guid RequestedBy, string Payload, Guid SubjectId);

    private static async Task<PendingRequest?> LockRequestAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var command = IdentityDb.Command(c, tx, "select action_type, status, requested_by, payload::text, subject_id from iam.maker_checker_requests where id = $1 for update", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new PendingRequest(reader.GetString(0), reader.GetString(1), reader.GetGuid(2), reader.GetString(3), reader.GetGuid(4))
            : null;
    }

    /// <summary>
    /// Pending requests older than <c>iam.maker_checker.expiry_days</c> (default 7) become expired and apply nothing. Run
    /// before every decision in its own transaction, so an expiry is recorded even when the decision is refused.
    /// </summary>
    private Task<int> ExpireOldRequestsAsync(CancellationToken ct) => ExpirePendingAsync(ct);

    /// <summary>
    /// The expiry above as its own step (slice S1.11 Build item 5): the daily job <c>kernel.maker_checker_expire</c> calls it,
    /// so requests nobody touches also expire on time. A change of a kind that waits while its record is open (<see cref="IHeldUntilClosed"/>, R-3612) ends only once that record is closed, and its
    /// module tells the person who asked. Returns the number of requests that expired.
    /// </summary>
    public async Task<int> ExpirePendingAsync(CancellationToken ct)
    {
        var expired = 0;
        var now = clock.UtcNow;
        var by = actor.UserId;
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, ct).ConfigureAwait(false);
        await using var tx = await c.BeginTransactionAsync(ct).ConfigureAwait(false);
        var days = await AccessDb.SettingIntAsync(c, tx, IdentitySettings.MakerCheckerExpiryDays, 7, ct).ConfigureAwait(false);
        var before = now.AddDays(-days);
        await using (var command = IdentityDb.Command(c, tx, """
            update iam.maker_checker_requests set status = 'expired', updated_at = $1, updated_by = $2, row_version = row_version + 1
            where status = 'pending' and created_at <= $3 and not action_type = any($4)
            returning id, action_type, requested_by
            """, now, by, before, KindsHeldUntilClosed(HeldHandlers)))
        {
            var ended = new List<(Guid Id, string Action, Guid RequestedBy)>();
            await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    ended.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2)));
                }
            }

            foreach (var (id, action, requestedBy) in ended)
            {
                await AccessDb.RaiseAsync(c, tx, AccessEvents.ChangeExpired, "iam.maker_checker_request", id, by, now, new { expiry_days = days, action, requested_by = requestedBy }, ct).ConfigureAwait(false);
                expired++;
            }
        }

        foreach (var handler in HeldHandlers)
        {
            if (handler is IHeldUntilClosed until)
            {
                expired += await ExpireClosedAsync(c, tx, handler.Kind, until, before, days, now, by, ct).ConfigureAwait(false);
            }
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return expired;
    }

    /// <summary>The kinds that wait while the record they belong to is open: no list or count leaves one out because of its age.</summary>
    internal static string[] KindsHeldUntilClosed(IEnumerable<IHeldChangeHandler> handlers) => [.. handlers.Where(h => h is IHeldUntilClosed).Select(h => h.Kind)];

    private static async Task<int> ExpireClosedAsync(
        NpgsqlConnection c, NpgsqlTransaction tx, string kind, IHeldUntilClosed until, DateTimeOffset before, int days, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var old = new List<(HeldChange Change, Guid Subject)>();
        await using (var command = IdentityDb.Command(c, tx, """
            select id, requested_by, payload::text, reason, created_at, subject_id from iam.maker_checker_requests
            where status = 'pending' and created_at <= $1 and action_type = $2 order by created_at, id for update
            """, before, kind))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                old.Add((new HeldChange(reader.GetGuid(0), kind, reader.GetGuid(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4)), reader.GetGuid(5)));
            }
        }

        if (old.Count == 0)
        {
            return 0;
        }

        var closed = await until.ClosedAsync([.. old.Select(o => o.Subject).Distinct()], tx, ct).ConfigureAwait(false);
        var ended = old.Where(o => closed.Contains(o.Subject)).ToList();
        foreach (var (change, subject) in ended)
        {
            await IdentityDb.ExecuteAsync(c, tx, "update iam.maker_checker_requests set status = 'expired', updated_at = $2, updated_by = $3, row_version = row_version + 1 where id = $1",
                ct, change.RequestId, now, by).ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, AccessEvents.ChangeExpired, "iam.maker_checker_request", change.RequestId, by, now, new { expiry_days = days }, ct).ConfigureAwait(false);
            await until.EndedAsync(change, subject, tx, ct).ConfigureAwait(false);
        }

        return ended.Count;
    }

    // ================================================================== applying a change

    private static async Task<AccessResult> ApplyAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct) =>
        change.Kind switch
        {
            AccessChange.SetPermissions => await ApplyPermissionsAsync(c, tx, change, now, by, ct).ConfigureAwait(false),
            AccessChange.SetDataScopes => await ApplyScopesAsync(c, tx, change, now, by, ct).ConfigureAwait(false),
            AccessChange.SetFieldPolicies => await ApplyFieldsAsync(c, tx, change, now, by, ct).ConfigureAwait(false),
            AccessChange.Assign => await ApplyAssignAsync(c, tx, change, now, by, group: false, ct).ConfigureAwait(false),
            AccessChange.AssignGroup => await ApplyAssignAsync(c, tx, change, now, by, group: true, ct).ConfigureAwait(false),
            AccessChange.EndAssignment => await ApplyEndAsync(c, tx, change, now, by, group: false, ct).ConfigureAwait(false),
            AccessChange.EndGroupRole => await ApplyEndAsync(c, tx, change, now, by, group: true, ct).ConfigureAwait(false),
            AccessChange.AddMember => await ApplyAddMemberAsync(c, tx, change, now, by, ct).ConfigureAwait(false),
            AccessChange.RemoveMember => await ApplyRemoveMemberAsync(c, tx, change, now, by, ct).ConfigureAwait(false),
            AccessChange.SetSetting or AccessChange.ChangeSetting => await ApplySettingAsync(c, tx, change, now, by, ct).ConfigureAwait(false),
            AccessChange.SaveBankAccount or AccessChange.DeleteBankAccount when change.BankAccount is { } bank =>
                await Org.OrganizationAdministrationService.ApplyAsync(c, tx, bank, now, by, ct).ConfigureAwait(false),
            AccessChange.AuthenticatorOff => await ApplyAuthenticatorOffAsync(c, tx, change, now, by, ct).ConfigureAwait(false),
            AccessChange.SodRuleChange when change.Sod is not null => await ApplySodAsync(c, tx, change, now, by, ct).ConfigureAwait(false),
            AccessChange.ActivateWorkflowVersion => AccessResult.Done(await Workflow.WorkflowAdministrationService.ApplyHeldActivationAsync(c, tx, change.WorkflowVersionId!.Value, now, by, ct).ConfigureAwait(false)),
            _ => AccessResult.Invalid("errors.data.invalid_request"),
        };

    private static async Task<AccessResult> ApplyPermissionsAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var roleId = change.RoleId!.Value;
        if (await AccessDb.LockRoleAsync(c, tx, roleId, ct).ConfigureAwait(false) is not { } role)
        {
            return AccessResult.NotFound;
        }

        var current = await AccessDb.RolePermissionsAsync(c, tx, roleId, ct).ConfigureAwait(false);
        var (addedList, removedList) = change.PermissionDelta(current);
        await WritePermissionsAsync(c, tx, roleId, addedList, removedList, ct).ConfigureAwait(false);
        await AccessDb.TouchRoleAsync(c, tx, roleId, by, now, ct).ConfigureAwait(false);
        await AccessDb.RaiseAsync(c, tx, AccessEvents.RolePermissionsChanged, "iam.role", roleId, by, now, new { code = role.Code, added = addedList, removed = removedList, reason = change.Reason }, ct).ConfigureAwait(false);
        return AccessResult.Done(roleId);
    }

    private static async Task WritePermissionsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid roleId, IReadOnlyList<string> added, IReadOnlyList<string> removed, CancellationToken ct)
    {
        await IdentityDb.ExecuteAsync(c, tx, """
            delete from iam.role_permissions rp using iam.permissions p where rp.permission_id = p.id and rp.role_id = $1 and p.code = any($2)
            """, ct, roleId, removed.ToArray()).ConfigureAwait(false);
        await IdentityDb.ExecuteAsync(c, tx, """
            insert into iam.role_permissions (role_id, permission_id) select $1, id from iam.permissions where code = any($2) and retired_at is null
            on conflict do nothing
            """, ct, roleId, added.ToArray()).ConfigureAwait(false);
    }

    private static async Task WriteScopesAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid roleId, IReadOnlyList<RoleScopeChange> scopes, CancellationToken ct)
    {
        foreach (var scope in scopes)
        {
            if (scope.DataScopeId is { } id)
            {
                await IdentityDb.ExecuteAsync(c, tx, """
                    insert into iam.role_data_scopes (role_id, resource_type, data_scope_id) values ($1, $2, $3)
                    on conflict (role_id, resource_type) do update set data_scope_id = excluded.data_scope_id
                    """, ct, roleId, scope.Resource, id).ConfigureAwait(false);
            }
            else
            {
                await IdentityDb.ExecuteAsync(c, tx, "delete from iam.role_data_scopes where role_id = $1 and resource_type = $2", ct, roleId, scope.Resource).ConfigureAwait(false);
            }
        }
    }

    private static async Task<AccessResult> ApplyScopesAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var roleId = change.RoleId!.Value;
        if (await AccessDb.LockRoleAsync(c, tx, roleId, ct).ConfigureAwait(false) is not { } role)
        {
            return AccessResult.NotFound;
        }

        await WriteScopesAsync(c, tx, roleId, change.Scopes!, ct).ConfigureAwait(false);
        await AccessDb.TouchRoleAsync(c, tx, roleId, by, now, ct).ConfigureAwait(false);
        await AccessDb.RaiseAsync(c, tx, AccessEvents.RoleDataScopesChanged, "iam.role", roleId, by, now, new { code = role.Code, scopes = change.Scopes, reason = change.Reason }, ct).ConfigureAwait(false);
        return AccessResult.Done(roleId);
    }

    private static async Task<AccessResult> ApplyFieldsAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var roleId = change.RoleId!.Value;
        if (await AccessDb.LockRoleAsync(c, tx, roleId, ct).ConfigureAwait(false) is not { } role)
        {
            return AccessResult.NotFound;
        }

        foreach (var field in change.Fields!)
        {
            if (field.Access is { } level)
            {
                await IdentityDb.ExecuteAsync(c, tx, """
                    insert into iam.field_policies (id, role_id, resource_type, field_key, access, created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, $5, $6, $7, $6, $7)
                    on conflict (role_id, resource_type, field_key) do update set access = excluded.access, updated_at = excluded.updated_at,
                        updated_by = excluded.updated_by, row_version = iam.field_policies.row_version + 1
                    """, ct, Guid.CreateVersion7(now), roleId, field.Resource, field.Field, level, now, by).ConfigureAwait(false);
            }
            else
            {
                await IdentityDb.ExecuteAsync(c, tx, "delete from iam.field_policies where role_id = $1 and resource_type = $2 and field_key = $3", ct, roleId, field.Resource, field.Field).ConfigureAwait(false);
            }
        }

        await AccessDb.TouchRoleAsync(c, tx, roleId, by, now, ct).ConfigureAwait(false);
        await AccessDb.RaiseAsync(c, tx, AccessEvents.RoleFieldPoliciesChanged, "iam.role", roleId, by, now, new { code = role.Code, fields = change.Fields, reason = change.Reason }, ct).ConfigureAwait(false);
        return AccessResult.Done(roleId);
    }

    private static async Task<AccessResult> ApplyAssignAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, bool group, CancellationToken ct)
    {
        if (await AccessDb.LockRoleAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false) is not { } role)
        {
            return AccessResult.Invalid(RoleNotFound);
        }

        var id = Guid.CreateVersion7(now);
        if (group)
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into iam.user_group_roles (id, group_id, role_id, company_id, reason, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $8, $9)
                """, ct, id, change.GroupId, change.RoleId, change.CompanyId, change.Reason, change.ValidFrom, change.ValidTo, now, by).ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, AccessEvents.GroupRoleAssigned, "iam.user_group", change.GroupId!.Value, by, now,
                new { assignment_id = id, role = role.Code, company_id = change.CompanyId, valid_from = change.ValidFrom, valid_to = change.ValidTo, reason = change.Reason, granted_unheld = change.GrantedUnheld }, ct).ConfigureAwait(false);
        }
        else
        {
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into iam.user_roles (id, user_id, role_id, company_id, reason, valid_from, valid_to, created_at, created_by, updated_at, updated_by)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $8, $9)
                """, ct, id, change.UserId, change.RoleId, change.CompanyId, change.Reason, change.ValidFrom, change.ValidTo, now, by).ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, AccessEvents.RoleAssigned, "iam.user", change.UserId!.Value, by, now,
                new { assignment_id = id, role = role.Code, company_id = change.CompanyId, valid_from = change.ValidFrom, valid_to = change.ValidTo, reason = change.Reason, granted_unheld = change.GrantedUnheld }, ct).ConfigureAwait(false);
        }

        return AccessResult.Done(id);
    }

    private static async Task<AccessResult> ApplyEndAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, bool group, CancellationToken ct)
    {
        var table = group ? "iam.user_group_roles" : "iam.user_roles";
        var id = change.AssignmentId!.Value;
        var end = change.EndDate!.Value;
        await using (var command = IdentityDb.Command(c, tx, $"select valid_from, valid_to from {table} where id = $1 for update", id))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return AccessResult.NotFound;
            }

            if (!reader.IsDBNull(1) && reader.GetFieldValue<DateOnly>(1) <= end)
            {
                return AccessResult.Invalid(AlreadyEnded);
            }
        }

        var admins = await TenantAdminGuard.CountAsync(c, tx, Today(now), ct).ConfigureAwait(false);

        // An assignment that would end on or before its first day never applied: it is removed (the event keeps the record).
        var removed = await IdentityDb.ExecuteAsync(c, tx, $"delete from {table} where id = $1 and valid_from >= $2", ct, id, end).ConfigureAwait(false) > 0;
        if (!removed)
        {
            // S1.63c (R-836): a new end date of a person's role is announced again when it comes near.
            var notice = group ? string.Empty : ", expiry_notified_at = null";
            await IdentityDb.ExecuteAsync(c, tx, $"update {table} set valid_to = $2{notice}, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", ct, id, end, now, by).ConfigureAwait(false);
        }

        if (await TenantAdminGuard.RemovedLastAsync(c, tx, admins, Today(now), ct).ConfigureAwait(false))
        {
            return AccessResult.Invalid(TenantAdminGuard.LastAdmin);
        }

        await AccessDb.RaiseAsync(c, tx, group ? AccessEvents.GroupRoleEnded : AccessEvents.RoleAssignmentEnded, group ? "iam.user_group_role" : "iam.user_role", id, by, now,
            new { end_date = end, removed, reason = change.Reason }, ct).ConfigureAwait(false);
        return AccessResult.Done(id);
    }

    private static async Task<AccessResult> ApplyAddMemberAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var added = await IdentityDb.ExecuteAsync(c, tx, """
            insert into iam.user_group_members (group_id, user_id)
            select g.id, u.id from iam.user_groups g, iam.users u
            where g.id = $1 and not g.is_deleted and u.id = $2 and not u.is_deleted and not u.is_system
            on conflict do nothing
            """, ct, change.GroupId, change.UserId).ConfigureAwait(false);
        if (added == 0)
        {
            return AccessResult.Invalid(MemberExists);
        }

        await AccessDb.RaiseAsync(c, tx, AccessEvents.GroupMemberAdded, "iam.user_group", change.GroupId!.Value, by, now, new { user_id = change.UserId, granted_unheld = change.GrantedUnheld }, ct).ConfigureAwait(false);
        return AccessResult.Done(change.GroupId);
    }

    private static async Task<AccessResult> ApplyRemoveMemberAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var admins = await TenantAdminGuard.CountAsync(c, tx, Today(now), ct).ConfigureAwait(false);
        var removed = await IdentityDb.ExecuteAsync(c, tx, "delete from iam.user_group_members where group_id = $1 and user_id = $2", ct, change.GroupId, change.UserId).ConfigureAwait(false);
        if (removed == 0)
        {
            return AccessResult.NotFound;
        }

        if (await TenantAdminGuard.RemovedLastAsync(c, tx, admins, Today(now), ct).ConfigureAwait(false))
        {
            return AccessResult.Invalid(TenantAdminGuard.LastAdmin);
        }

        await AccessDb.RaiseAsync(c, tx, AccessEvents.GroupMemberRemoved, "iam.user_group", change.GroupId!.Value, by, now, new { user_id = change.UserId }, ct).ConfigureAwait(false);
        return AccessResult.Done(change.GroupId);
    }

    // ================================================================== assignments (FR-ADM-ROL-04)

    public Task<AccessResult> AssignAsync(Guid? userId, Guid? roleId, Guid? companyId, DateOnly? validFrom, DateOnly? validTo, string? reason, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.AssignRoles, async (c, tx, now, by) =>
        {
            if (await CheckAssignmentAsync(c, tx, roleId, companyId, validFrom, validTo, reason, now, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                return problem;
            }

            if (userId is null || !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.users where id = $1 and not is_deleted and not is_system)", cancellationToken, userId).ConfigureAwait(false))
            {
                return AccessResult.Invalid(UserNotFound);
            }

            var change = new AccessChange { Kind = AccessChange.Assign, UserId = userId, RoleId = roleId, CompanyId = companyId, ValidFrom = validFrom ?? Today(now), ValidTo = validTo, Reason = reason };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<AccessResult> EndAsync(Guid assignmentId, DateOnly? endDate, string? reason, CancellationToken cancellationToken) =>
        EndAnyAsync(assignmentId, endDate, reason, group: false, cancellationToken);

    public Task<AccessResult> EndGroupRoleAsync(Guid groupRoleId, DateOnly? endDate, string? reason, CancellationToken cancellationToken) =>
        EndAnyAsync(groupRoleId, endDate, reason, group: true, cancellationToken);

    private Task<AccessResult> EndAnyAsync(Guid id, DateOnly? endDate, string? reason, bool group, CancellationToken cancellationToken) =>
        RunAsync(group ? AccessControlPermissions.ManageGroups : AccessControlPermissions.AssignRoles, async (c, tx, now, by) =>
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            var end = endDate ?? Today(now);
            if (end < Today(now))
            {
                return AccessResult.Invalid(EndInPast);
            }

            Guid roleId;
            Guid? companyId;
            await using (var command = IdentityDb.Command(c, tx, $"select role_id, company_id, valid_to from {(group ? "iam.user_group_roles" : "iam.user_roles")} where id = $1", id))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return AccessResult.NotFound;
                }

                roleId = reader.GetGuid(0);
                companyId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
                if (!reader.IsDBNull(2) && reader.GetFieldValue<DateOnly>(2) <= end)
                {
                    return AccessResult.Invalid(AlreadyEnded);
                }
            }

            if (!await caller.CoversCompanyAsync(AccessControlPermissions.AssignRoles, companyId, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.Forbidden(CompanyNotCovered);
            }

            var change = new AccessChange { Kind = group ? AccessChange.EndGroupRole : AccessChange.EndAssignment, AssignmentId = id, RoleId = roleId, CompanyId = companyId, EndDate = end, Reason = reason };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Role, company, dates and reason of a new assignment, and the caller's right to give roles for that company.</summary>
    private async Task<AccessResult?> CheckAssignmentAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid? roleId, Guid? companyId, DateOnly? validFrom, DateOnly? validTo, string? reason, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return AccessResult.Invalid(ReasonRequired);
        }

        var from = validFrom ?? Today(now);
        if (validTo is { } to && to <= from)
        {
            return AccessResult.Invalid(DatesInvalid);
        }

        if (roleId is null || !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.roles where id = $1 and not is_deleted)", ct, roleId).ConfigureAwait(false))
        {
            return AccessResult.Invalid(RoleNotFound);
        }

        if (companyId is not null && !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from org.companies where id = $1 and not is_deleted)", ct, companyId).ConfigureAwait(false))
        {
            return AccessResult.Invalid(CompanyNotFound);
        }

        // A role given for company A is given only by someone who may give roles in company A (ruling A).
        return await caller.CoversCompanyAsync(AccessControlPermissions.AssignRoles, companyId, ct).ConfigureAwait(false) ? null : AccessResult.Forbidden(CompanyNotCovered);
    }

    // ================================================================== groups (FR-ADM-USR-06, CR-019)

    public Task<AccessResult> CreateGroupAsync(string? code, IReadOnlyDictionary<string, string>? name, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageGroups, async (c, tx, now, by) =>
        {
            if (code is null || !CodePattern().IsMatch(code))
            {
                return AccessResult.Invalid(CodeInvalid);
            }

            if (!HasText(name))
            {
                return AccessResult.Invalid(NameRequired);
            }

            var id = Guid.CreateVersion7(now);
            await IdentityDb.ExecuteAsync(c, tx, """
                insert into iam.user_groups (id, code, name_i18n, created_at, created_by, updated_at, updated_by) values ($1, $2, $3, $4, $5, $4, $5)
                """, cancellationToken, id, code, Json(name!), now, by).ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, AccessEvents.GroupCreated, "iam.user_group", id, by, now, new { code, name }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(id);
        }, cancellationToken);

    public Task<AccessResult> RenameGroupAsync(Guid groupId, IReadOnlyDictionary<string, string>? name, long? rowVersion, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageGroups, async (c, tx, now, by) =>
        {
            if (!HasText(name))
            {
                return AccessResult.Invalid(NameRequired);
            }

            if (rowVersion is null)
            {
                return AccessResult.Invalid(RowVersionRequired);
            }

            var current = await IdentityDb.ScalarAsync<long?>(c, tx, "select row_version from iam.user_groups where id = $1 and not is_deleted for update", cancellationToken, groupId).ConfigureAwait(false);
            if (current is null)
            {
                return AccessResult.NotFound;
            }

            if (current != rowVersion)
            {
                return AccessResult.Conflict(ConcurrencyConflict);
            }

            await IdentityDb.ExecuteAsync(c, tx, "update iam.user_groups set name_i18n = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1", cancellationToken, groupId, Json(name!), now, by).ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, AccessEvents.GroupRenamed, "iam.user_group", groupId, by, now, new { name }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(groupId);
        }, cancellationToken);

    public Task<AccessResult> ArchiveGroupAsync(Guid groupId, string? reason, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageGroups, async (c, tx, now, by) =>
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            var admins = await TenantAdminGuard.CountAsync(c, tx, Today(now), cancellationToken).ConfigureAwait(false);
            var archived = await IdentityDb.ExecuteAsync(c, tx, """
                update iam.user_groups set is_deleted = true, deleted_at = $2, deleted_by = $3, updated_at = $2, updated_by = $3, row_version = row_version + 1
                where id = $1 and not is_deleted
                """, cancellationToken, groupId, now, by).ConfigureAwait(false);
            if (archived == 0)
            {
                return AccessResult.NotFound;
            }

            if (await TenantAdminGuard.RemovedLastAsync(c, tx, admins, Today(now), cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.Invalid(TenantAdminGuard.LastAdmin);
            }

            await AccessDb.RaiseAsync(c, tx, AccessEvents.GroupArchived, "iam.user_group", groupId, by, now, new { reason }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(groupId);
        }, cancellationToken);

    public Task<AccessResult> AddMemberAsync(Guid groupId, Guid? userId, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageGroups, async (c, tx, now, by) =>
        {
            if (!await GroupExistsAsync(c, tx, groupId, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.NotFound;
            }

            if (userId is null || !await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.users where id = $1 and not is_deleted and not is_system)", cancellationToken, userId).ConfigureAwait(false))
            {
                return AccessResult.Invalid(UserNotFound);
            }

            if (await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.user_group_members where group_id = $1 and user_id = $2)", cancellationToken, groupId, userId).ConfigureAwait(false))
            {
                return AccessResult.Invalid(MemberExists);
            }

            // Joining a group gives its roles: the same rules as assigning them (cannot grant unheld, maker-checker).
            var change = new AccessChange { Kind = AccessChange.AddMember, GroupId = groupId, UserId = userId };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<AccessResult> RemoveMemberAsync(Guid groupId, Guid userId, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageGroups, async (c, tx, now, by) =>
        {
            if (!await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.user_group_members m join iam.user_groups g on g.id = m.group_id and not g.is_deleted where m.group_id = $1 and m.user_id = $2)", cancellationToken, groupId, userId).ConfigureAwait(false))
            {
                return AccessResult.NotFound;
            }

            var change = new AccessChange { Kind = AccessChange.RemoveMember, GroupId = groupId, UserId = userId };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    public Task<AccessResult> AssignGroupAsync(Guid groupId, Guid? roleId, Guid? companyId, DateOnly? validFrom, DateOnly? validTo, string? reason, CancellationToken cancellationToken) =>
        RunAsync(AccessControlPermissions.ManageGroups, async (c, tx, now, by) =>
        {
            if (!await GroupExistsAsync(c, tx, groupId, cancellationToken).ConfigureAwait(false))
            {
                return AccessResult.NotFound;
            }

            if (await CheckAssignmentAsync(c, tx, roleId, companyId, validFrom, validTo, reason, now, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                return problem;
            }

            var change = new AccessChange { Kind = AccessChange.AssignGroup, GroupId = groupId, RoleId = roleId, CompanyId = companyId, ValidFrom = validFrom ?? Today(now), ValidTo = validTo, Reason = reason };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    private static async Task<bool> GroupExistsAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid groupId, CancellationToken ct) =>
        await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.user_groups where id = $1 and not is_deleted)", ct, groupId).ConfigureAwait(false);
}
