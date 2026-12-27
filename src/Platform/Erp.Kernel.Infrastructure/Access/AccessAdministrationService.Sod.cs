using Erp.BuildingBlocks.Application.Security;
using Erp.Kernel.Application.Access;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// Segregation of duties (slice S1.63c Build items 13, 14 and 16; FR-KRN-IAM-15, FR-ADM-ROL-08; R-830 to R-835):
/// <list type="bullet">
/// <item>Every change that gives a person permissions (a role to a user or a group, a member to a group, permissions to a role) is checked against the
/// user-scope rules in force: a block rule refuses it with the rule named and the refusal is recorded; a warn rule records a finding and the answer warns the
/// person who asked. The check runs again when a held change is approved, on the state of that day.</item>
/// <item>Approving a held change (kernel or module) is also a decision: the document-scope rules of <see cref="SodRuntime"/> apply to it.</item>
/// <item>Adding, changing and ending a rule is a change held for a second person while <c>iam.maker_checker.sensitive_roles</c> is on; nobody approves
/// their own (FR-XM-32), and the approver needs <see cref="SodPermissions.Manage"/>.</item>
/// </list>
/// </summary>
public sealed partial class AccessAdministrationService : ISodService
{
    private readonly List<SodFindingDraft> _sodRefusals = [];
    private readonly List<SodHit> _sodWarnings = [];

    private SodRuntime? Runtime => services.GetService<SodRuntime>();

    private SodCatalog Catalog => services.GetService<SodCatalog>() ?? new SodCatalog([]);

    // ================================================================== checks at assignment (Build item 13)

    /// <summary>The conflicts a change brings, per person: what it adds against what each person holds now, later or in pending held assignments.</summary>
    /// <remarks><paramref name="lockGate"/> false only for the read-only answer of the approvals inbox (review S1.63c re-check N1): it decides nothing, so it never waits for or holds up a change.</remarks>
    private async Task<List<(Guid UserId, SodConflict Conflict)>> SodConflictsAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid? requestId, CancellationToken ct, bool lockGate = true)
    {
        var found = new List<(Guid, SodConflict)>();
        if (change.Kind is not (AccessChange.Assign or AccessChange.AssignGroup or AccessChange.AddMember or AccessChange.SetPermissions))
        {
            return found;
        }

        var today = Today(clock.UtcNow);
        var rules = await SodStore.RulesOnAsync(c, tx, today, ct).ConfigureAwait(false);
        var codes = SodStore.UserScopeCodes(rules);
        if (codes.Length == 0)
        {
            return found;
        }

        // Review H1: decide one change at a time while a user rule is in force, so parallel changes cannot each give one side.
        if (lockGate)
        {
            await IdentityDb.ExecuteAsync(c, tx, "select pg_advisory_xact_lock($1)", ct, SodStore.GateLock).ConfigureAwait(false);
        }

        // What the change adds, per person.
        var added = new Dictionary<Guid, List<SodHolding>>();
        void Add(Guid user, IEnumerable<SodHolding> holdings)
        {
            if (!added.TryGetValue(user, out var list))
            {
                added[user] = list = [];
            }

            list.AddRange(holdings);
        }

        switch (change.Kind)
        {
            case AccessChange.Assign:
            {
                var (roleCode, permissions) = await SodStore.RoleAsync(c, tx, change.RoleId!.Value, codes, ct).ConfigureAwait(false);
                Add(change.UserId!.Value, permissions.Select(p => new SodHolding(p, change.RoleId.Value, roleCode, change.CompanyId, change.ValidFrom ?? today, change.ValidTo, true)));
                break;
            }

            case AccessChange.AssignGroup:
            {
                var (roleCode, permissions) = await SodStore.RoleAsync(c, tx, change.RoleId!.Value, codes, ct).ConfigureAwait(false);
                var via = "group:" + await IdentityDb.ScalarAsync<string>(c, tx, "select code from iam.user_groups where id = $1", ct, change.GroupId).ConfigureAwait(false);
                foreach (var member in await SodStore.MembersAsync(c, tx, change.GroupId!.Value, ct).ConfigureAwait(false))
                {
                    Add(member, permissions.Select(p => new SodHolding(p, change.RoleId.Value, roleCode, change.CompanyId, change.ValidFrom ?? today, change.ValidTo, true, via)));
                }

                break;
            }

            case AccessChange.AddMember:
            {
                var via = "group:" + await IdentityDb.ScalarAsync<string>(c, tx, "select code from iam.user_groups where id = $1", ct, change.GroupId).ConfigureAwait(false);
                foreach (var (roleId, companyId, from, to) in await SodStore.GroupRolesAsync(c, tx, change.GroupId!.Value, today, ct).ConfigureAwait(false))
                {
                    var (roleCode, permissions) = await SodStore.RoleAsync(c, tx, roleId, codes, ct).ConfigureAwait(false);
                    Add(change.UserId!.Value, permissions.Select(p => new SodHolding(p, roleId, roleCode, companyId, from, to, true, via)));
                }

                break;
            }

            case AccessChange.SetPermissions:
            {
                var current = await AccessDb.RolePermissionsAsync(c, tx, change.RoleId!.Value, ct).ConfigureAwait(false);
                var newCodes = change.PermissionDelta(current).Added.Where(codes.Contains).ToList();
                if (newCodes.Count == 0)
                {
                    break;
                }

                var roleCode = await IdentityDb.ScalarAsync<string>(c, tx, "select code from iam.roles where id = $1", ct, change.RoleId).ConfigureAwait(false) ?? string.Empty;
                foreach (var (user, companyId, from, to, via) in await SodStore.RoleHoldersAsync(c, tx, change.RoleId.Value, today, ct).ConfigureAwait(false))
                {
                    Add(user, newCodes.Select(p => new SodHolding(p, change.RoleId.Value, roleCode, companyId, from, to, true, via)));
                }

                break;
            }
        }

        foreach (var (user, holdings) in added.Where(a => a.Value.Count > 0))
        {
            var held = await SodStore.HoldingsAsync(c, tx, user, today, codes, requestId, ct).ConfigureAwait(false);
            foreach (var conflict in SodRuleSet.UserConflicts(rules, [.. held, .. holdings], today, onlyNew: true))
            {
                found.Add((user, conflict));
            }
        }

        return found;
    }

    /// <summary>
    /// Applies the rules to a change about to be applied or held: a block rule refuses it (the findings are written by <see cref="RunAsync"/> after the
    /// rollback); warn rules are written now, in the change's transaction, and named in the answer.
    /// </summary>
    private async Task<AccessResult?> SodGateAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid? requestId, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var conflicts = await SodConflictsAsync(c, tx, change, requestId, ct).ConfigureAwait(false);
        if (conflicts.Count == 0)
        {
            return null;
        }

        var (subjectType, subjectId) = change.Subject();
        SodFindingDraft Draft((Guid UserId, SodConflict Conflict) x, string outcome) =>
            new(x.Conflict.Rule, x.UserId, SodStore.FindingAssignment, outcome, x.Conflict.CompanyId, change.Kind, requestId is null ? subjectType : "iam.maker_checker_requests",
                requestId ?? subjectId, SodStore.Detail(x.Conflict, requestId));
        var blocks = conflicts.Where(x => x.Conflict.Rule.IsBlock).ToList();
        if (blocks.Count > 0)
        {
            _sodRefusals.AddRange(blocks.Select(x => Draft(x, SodStore.Refused)));
            return AccessResult.Forbidden(SodCodes.ErrorConflict) with { Sod = [.. blocks.Select(x => SodRuleSet.Hit(x.Conflict, x.UserId))] };
        }

        await SodStore.WriteAsync(c, tx, conflicts.Select(x => Draft(x, SodStore.Warned)), by, now, ct).ConfigureAwait(false);
        _sodWarnings.AddRange(conflicts.Select(x => SodRuleSet.Hit(x.Conflict, x.UserId)));
        return null;
    }

    /// <summary>The refusal the rules would give a held change now (the inbox), without recording anything.</summary>
    private async Task<string?> SodProblemAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, Guid? requestId, CancellationToken ct) =>
        (await SodConflictsAsync(c, tx, change, requestId, ct, lockGate: false).ConfigureAwait(false)).Any(x => x.Conflict.Rule.IsBlock) ? SodCodes.ErrorConflict : null;

    /// <summary>The answer with the warn rules met on the way (a done or held change).</summary>
    private AccessResult WithWarnings(AccessResult result) =>
        _sodWarnings.Count == 0 || result.Outcome is not (AccessOutcome.Done or AccessOutcome.Pending) ? result : result with { Sod = [.. _sodWarnings] };

    /// <summary>After a refused change was rolled back: the refusals found by the assignment check and by the runtime check, in a transaction of their own.</summary>
    private async Task RecordSodRefusalsAsync(NpgsqlConnection c, Guid by, CancellationToken ct)
    {
        if (_sodRefusals.Count > 0)
        {
            var findings = _sodRefusals.ToList();
            _sodRefusals.Clear();
            await SodStore.WriteOwnAsync(c, findings, by, clock.UtcNow, ct).ConfigureAwait(false);
        }

        if (Runtime is { } runtime)
        {
            await runtime.RecordRefusalAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>The runtime check of approving a held change <c>approve:&lt;kind&gt;</c> about its subject (R-831).</summary>
    private async Task<AccessResult?> SodApprovalAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid by, string kind, Guid subjectId, CancellationToken ct)
    {
        if (Runtime is not { } runtime)
        {
            return null;
        }

        var verdict = await runtime.CheckApprovalAsync(c, tx, by, kind, subjectId, null, ct).ConfigureAwait(false);
        _sodWarnings.AddRange(verdict.Warnings);
        return verdict.Refused ? AccessResult.Forbidden(SodCodes.ErrorConflict) with { Sod = verdict.Blocks } : null;
    }

    // ================================================================== rules (Build items 14 and 16)

    public async Task<IReadOnlyList<SodSuggestionView>> SuggestionsAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SodPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var active = (await SodStore.RulesOnAsync(c, null, Today(clock.UtcNow), cancellationToken).ConfigureAwait(false)).ToDictionary(r => r.Code, r => r.Id, StringComparer.Ordinal);
        return [.. Catalog.All.Select(s => new SodSuggestionView(s.Code, s.Module, s.Name, s.Description, s.Severity, s.Scope, s.Left, s.Right, active.TryGetValue(s.Code, out var id) ? id : null))];
    }

    public async Task<IReadOnlyList<SodRuleView>?> RulesAsync(bool history, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SodPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var today = Today(clock.UtcNow);
        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await ApiClientService.ReadAsync(c, null, """
            select r.id, r.code, r.name_i18n::text, r.description_i18n::text, r.severity, r.scope, r.left_code, r.right_code, r.source, r.module_id, r.valid_from, r.valid_to,
                   r.reason, r.row_version, r.updated_at, u.display_name
            from iam.sod_rules r left join iam.users u on u.id = r.updated_by
            where $1 or r.valid_to is null or r.valid_to > $2
            order by r.code, r.valid_from desc
            """, x => new SodRuleView(x.GetGuid(0), x.GetString(1), SodStore.Names(x.GetString(2)), x.IsDBNull(3) ? null : SodStore.Names(x.GetString(3)), x.GetString(4), x.GetString(5),
                x.GetString(6), x.GetString(7), x.GetString(8), x.GetString(9), x.GetFieldValue<DateOnly>(10), x.IsDBNull(11) ? null : x.GetFieldValue<DateOnly>(11),
                x.IsDBNull(12) ? null : x.GetString(12),
                x.GetFieldValue<DateOnly>(10) <= today && (x.IsDBNull(11) || x.GetFieldValue<DateOnly>(11) > today),
                x.GetInt64(13), x.GetFieldValue<DateTimeOffset>(14), x.IsDBNull(15) ? null : x.GetString(15)), cancellationToken, history, today).ConfigureAwait(false);
    }

    public Task<AccessResult> AddRuleAsync(SodRuleRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunAsync(SodPermissions.Manage, async (c, tx, now, by) =>
        {
            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            SodRuleEdit edit;
            if (request.SuggestionCode is { } suggested)
            {
                if (Catalog.Find(suggested) is not { } s)
                {
                    return AccessResult.Invalid(SodCodes.ErrorUnknownSuggestion);
                }

                edit = new SodRuleEdit(SodRuleEdit.Add, Guid.CreateVersion7(now), s.Code, request.Name is { Count: > 0 } n ? n : s.Name, s.Description, request.Severity ?? s.Severity,
                    s.Scope, s.Left, s.Right, "suggested", s.Module);
            }
            else
            {
                if (request.Code is { } code && Catalog.Find(code) is not null)
                {
                    return AccessResult.Invalid(SodCodes.ErrorCode); // a suggestion's code is added from the suggestion
                }

                edit = new SodRuleEdit(SodRuleEdit.Add, Guid.CreateVersion7(now), request.Code, request.Name, request.Description, request.Severity, request.Scope,
                    request.Left?.Trim(), request.Right?.Trim(), "tenant", "kernel");
            }

            var change = new AccessChange { Kind = AccessChange.SodRuleChange, Sod = edit, Reason = request.Reason };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<AccessResult> ChangeRuleAsync(Guid ruleId, SodRuleChangeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunAsync(SodPermissions.Manage, async (c, tx, now, by) =>
        {
            if (string.IsNullOrWhiteSpace(request.Reason))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            if (request.RowVersion is null)
            {
                return AccessResult.Invalid(RowVersionRequired);
            }

            var change = new AccessChange
            {
                Kind = AccessChange.SodRuleChange,
                Sod = new SodRuleEdit(SodRuleEdit.Change, ruleId, Name: request.Name, Description: request.Description, Severity: request.Severity, RowVersion: request.RowVersion),
                Reason = request.Reason,
            };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<AccessResult> EndRuleAsync(Guid ruleId, string? reason, CancellationToken cancellationToken) =>
        RunAsync(SodPermissions.Manage, async (c, tx, now, by) =>
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            var change = new AccessChange { Kind = AccessChange.SodRuleChange, Sod = new SodRuleEdit(SodRuleEdit.End, ruleId), Reason = reason };
            return await ValidateThenSubmitAsync(c, tx, change, now, by, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Checks a rule change (again when a held one is approved): the definition for an add, a version in force for a change or an end.</summary>
    private async Task<AccessResult?> ValidateSodAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, CancellationToken ct)
    {
        if (change.Sod is not { } edit)
        {
            return AccessResult.Invalid(InvalidRequest);
        }

        var today = Today(clock.UtcNow);
        if (edit.Operation == SodRuleEdit.Add)
        {
            if (!SodRuleSet.IsRuleCode(edit.Code))
            {
                return AccessResult.Invalid(SodCodes.ErrorCode);
            }

            if (edit.Name is null || !edit.Name.Values.Any(v => !string.IsNullOrWhiteSpace(v)))
            {
                return AccessResult.Invalid(SodCodes.ErrorName);
            }

            var known = (await ApiClientService.ReadAsync(c, tx, "select code from iam.permissions where retired_at is null and code = any($1)", r => r.GetString(0), ct,
                (object)new[] { edit.Left ?? string.Empty, edit.Right ?? string.Empty }).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
            if (SodRuleSet.CheckDefinition(edit.Severity, edit.Scope, edit.Left, edit.Right, known.Contains) is { } problem)
            {
                return AccessResult.Invalid(problem);
            }

            return await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.sod_rules where code = $1 and (valid_to is null or valid_to > $2))", ct, edit.Code, today).ConfigureAwait(false)
                ? AccessResult.Conflict(SodCodes.ErrorExists)
                : null;
        }

        var row = await IdentityDb.ScalarAsync<long?>(c, tx, "select row_version from iam.sod_rules where id = $1 and valid_from <= $2 and (valid_to is null or valid_to > $2)", ct, edit.RuleId, today).ConfigureAwait(false);
        if (row is null)
        {
            return AccessResult.Invalid(SodCodes.ErrorNotActive);
        }

        if (edit.Operation == SodRuleEdit.Change)
        {
            if (edit.RowVersion != row)
            {
                return AccessResult.Conflict(ConcurrencyConflict);
            }

            if (edit.Severity is not null && edit.Severity is not (SodRule.Block or SodRule.Warn))
            {
                return AccessResult.Invalid(SodCodes.ErrorSeverity);
            }

            if (edit.Name is not null && !edit.Name.Values.Any(v => !string.IsNullOrWhiteSpace(v)))
            {
                return AccessResult.Invalid(SodCodes.ErrorName);
            }

            return null;
        }

        return edit.Operation == SodRuleEdit.End ? null : AccessResult.Invalid(InvalidRequest);
    }

    /// <summary>
    /// Applies a rule change on the day it is applied (R-834): an add starts today; a change of a version that began before today ends it today and adds the
    /// next version from today (a version begun today is changed in place; the change log keeps the earlier text); an end stops it today, or, for a version begun
    /// today that already has findings, at the end of today (a finding never loses its rule).
    /// </summary>
    private static async Task<AccessResult> ApplySodAsync(NpgsqlConnection c, NpgsqlTransaction tx, AccessChange change, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var edit = change.Sod!;
        var today = Today(now);
        static JsonPayload? Json(IReadOnlyDictionary<string, string>? texts) => texts is null ? null : new JsonPayload(System.Text.Json.JsonSerializer.Serialize(texts));
        switch (edit.Operation)
        {
            case SodRuleEdit.Add:
                await IdentityDb.ExecuteAsync(c, tx, """
                    insert into iam.sod_rules (id, code, name_i18n, description_i18n, severity, scope, left_code, right_code, source, module_id, reason, valid_from,
                        created_at, created_by, updated_at, updated_by)
                    values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $13, $14)
                    """, ct, edit.RuleId, edit.Code, Json(edit.Name), Json(edit.Description), edit.Severity, edit.Scope, edit.Left, edit.Right, edit.Source, edit.Module, change.Reason,
                    today, now, by).ConfigureAwait(false);
                await AccessDb.RaiseAsync(c, tx, SodCodes.EventRuleAdded, "iam.sod_rule", edit.RuleId, by, now,
                    new { code = edit.Code, severity = edit.Severity, scope = edit.Scope, left = edit.Left, right = edit.Right, source = edit.Source, reason = change.Reason }, ct).ConfigureAwait(false);
                return AccessResult.Done(edit.RuleId);

            case SodRuleEdit.Change:
            {
                var current = (await ApiClientService.ReadAsync(c, tx, """
                    select code, name_i18n::text, description_i18n::text, severity, scope, left_code, right_code, source, module_id, valid_from from iam.sod_rules where id = $1 for update
                    """, r => (Code: r.GetString(0), Name: r.GetString(1), Description: r.IsDBNull(2) ? null : r.GetString(2), Severity: r.GetString(3), Scope: r.GetString(4),
                        Left: r.GetString(5), Right: r.GetString(6), Source: r.GetString(7), Module: r.GetString(8), From: r.GetFieldValue<DateOnly>(9)), ct, edit.RuleId).ConfigureAwait(false)).Single();
                var name = edit.Name is null ? new JsonPayload(current.Name) : Json(edit.Name);
                var description = edit.Description is null ? current.Description is null ? null : new JsonPayload(current.Description) : Json(edit.Description);
                var severity = edit.Severity ?? current.Severity;
                Guid id;
                if (current.From >= today)
                {
                    id = edit.RuleId;
                    await IdentityDb.ExecuteAsync(c, tx, """
                        update iam.sod_rules set name_i18n = $2, description_i18n = $3, severity = $4, reason = $5, updated_at = $6, updated_by = $7, row_version = row_version + 1 where id = $1
                        """, ct, id, name, description, severity, change.Reason, now, by).ConfigureAwait(false);
                }
                else
                {
                    id = Guid.CreateVersion7(now);
                    await IdentityDb.ExecuteAsync(c, tx, "update iam.sod_rules set valid_to = $2, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1",
                        ct, edit.RuleId, today, now, by).ConfigureAwait(false);
                    await IdentityDb.ExecuteAsync(c, tx, """
                        insert into iam.sod_rules (id, code, name_i18n, description_i18n, severity, scope, left_code, right_code, source, module_id, reason, valid_from,
                            created_at, created_by, updated_at, updated_by)
                        values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $13, $14)
                        """, ct, id, current.Code, name, description, severity, current.Scope, current.Left, current.Right, current.Source, current.Module, change.Reason, today, now, by).ConfigureAwait(false);
                }

                await AccessDb.RaiseAsync(c, tx, SodCodes.EventRuleChanged, "iam.sod_rule", id, by, now,
                    new { code = current.Code, previous_id = edit.RuleId, severity, reason = change.Reason }, ct).ConfigureAwait(false);
                return AccessResult.Done(id);
            }

            default:
            {
                var (code, from) = (await ApiClientService.ReadAsync(c, tx, "select code, valid_from from iam.sod_rules where id = $1 for update",
                    r => (r.GetString(0), r.GetFieldValue<DateOnly>(1)), ct, edit.RuleId).ConfigureAwait(false)).Single();
                string how;
                if (from < today)
                {
                    how = "ended";
                    await IdentityDb.ExecuteAsync(c, tx, "update iam.sod_rules set valid_to = $2, reason = $5, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1",
                        ct, edit.RuleId, today, now, by, change.Reason).ConfigureAwait(false);
                }
                else if (!await IdentityDb.ScalarAsync<bool>(c, tx, "select exists (select 1 from iam.sod_findings where rule_id = $1)", ct, edit.RuleId).ConfigureAwait(false))
                {
                    how = "removed";
                    await IdentityDb.ExecuteAsync(c, tx, "delete from iam.sod_rules where id = $1", ct, edit.RuleId).ConfigureAwait(false);
                }
                else
                {
                    how = "ends_tonight";
                    await IdentityDb.ExecuteAsync(c, tx, "update iam.sod_rules set valid_to = $2, reason = $5, updated_at = $3, updated_by = $4, row_version = row_version + 1 where id = $1",
                        ct, edit.RuleId, from.AddDays(1), now, by, change.Reason).ConfigureAwait(false);
                }

                await AccessDb.RaiseAsync(c, tx, SodCodes.EventRuleEnded, "iam.sod_rule", edit.RuleId, by, now, new { code, how, reason = change.Reason }, ct).ConfigureAwait(false);
                return AccessResult.Done(edit.RuleId);
            }
        }
    }

    // ================================================================== findings and the conflict report (Build item 14)

    public async Task<IReadOnlyList<SodFindingView>?> FindingsAsync(Guid? userId, Guid? before, int limit, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SodPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        var companies = await ApiClientService.ReadAsync(c, null, "select distinct company_id from iam.sod_findings where company_id is not null", r => (Guid?)r.GetGuid(0), cancellationToken).ConfigureAwait(false);
        var covered = await CoveredAsync(caller, SodPermissions.Read, companies, cancellationToken).ConfigureAwait(false);
        return await ApiClientService.ReadAsync(c, null, """
            select f.id, f.created_at, f.rule_id, r.code, r.name_i18n::text, f.user_id, u.display_name, f.kind, f.outcome, f.left_code, f.right_code, f.company_id, f.action,
                   f.object_type, f.object_id, f.note, f.created_by, b.display_name
            from iam.sod_findings f join iam.sod_rules r on r.id = f.rule_id
            left join iam.users u on u.id = f.user_id left join iam.users b on b.id = f.created_by
            where ($1::uuid is null or f.user_id = $1) and ($2::uuid is null or f.id < $2) and (f.company_id is null or f.company_id = any($4))
            order by f.id desc limit $3
            """, x => new SodFindingView(x.GetGuid(0), x.GetFieldValue<DateTimeOffset>(1), x.GetGuid(2), x.GetString(3), SodStore.Names(x.GetString(4)), x.GetGuid(5),
                x.IsDBNull(6) ? null : x.GetString(6), x.GetString(7), x.GetString(8), x.GetString(9), x.GetString(10), x.IsDBNull(11) ? null : x.GetGuid(11),
                x.IsDBNull(12) ? null : x.GetString(12), x.IsDBNull(13) ? null : x.GetString(13), x.IsDBNull(14) ? null : x.GetGuid(14), x.IsDBNull(15) ? null : x.GetString(15),
                x.GetGuid(16), x.IsDBNull(17) ? null : x.GetString(17)), cancellationToken, userId, before, Math.Clamp(limit, 1, 500), covered.ToArray()).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SodConflictLine>?> ConflictsAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SodPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await InCoveredAsync(caller, SodPermissions.Read, await ConflictReportAsync(c, null, Today(clock.UtcNow), cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The conflicts in the companies the right covers, and those that count in every company (R-2673).</summary>
    internal static async Task<List<SodConflictLine>> InCoveredAsync(ICallerAccess caller, string permission, List<SodConflictLine> lines, CancellationToken ct)
    {
        var covered = await CoveredAsync(caller, permission, lines.Select(l => l.CompanyId), ct).ConfigureAwait(false);
        return [.. lines.Where(l => l.CompanyId is not { } company || covered.Contains(company))];
    }

    private static async Task<HashSet<Guid>> CoveredAsync(ICallerAccess caller, string permission, IEnumerable<Guid?> companies, CancellationToken ct)
    {
        var covered = new HashSet<Guid>();
        foreach (var company in companies.OfType<Guid>().Distinct())
        {
            if (await caller.CoversCompanyAsync(permission, company, ct).ConfigureAwait(false))
            {
                covered.Add(company);
            }
        }

        return covered;
    }

    /// <summary>
    /// Everyone (not archived, not a system user) who holds both sides of a user-scope rule in force on <paramref name="today"/> through assignments valid that
    /// day, with the roles giving each side and the latest acknowledgement of that rule and person (FR-ADM-ROL-08).
    /// </summary>
    /// <remarks><paramref name="proposed"/> (review S1.63c M1): the report of rules not yet in force, for the impact of a rule before it is asked for.</remarks>
    internal static async Task<List<SodConflictLine>> ConflictReportAsync(NpgsqlConnection c, NpgsqlTransaction? tx, DateOnly today, CancellationToken ct, IReadOnlyList<SodRule>? proposed = null)
    {
        var rules = (proposed ?? await SodStore.RulesOnAsync(c, tx, today, ct).ConfigureAwait(false)).Where(r => r.Scope == SodRule.UserScope).ToList();
        var codes = SodStore.UserScopeCodes(rules);
        if (codes.Length == 0)
        {
            return [];
        }

        var rows = await ApiClientService.ReadAsync(c, tx, """
            with held as (
                select ur.user_id, ur.role_id, ur.company_id, ur.valid_from, ur.valid_to, 'user' as via from iam.user_roles ur
                where ur.valid_from <= $1 and (ur.valid_to is null or ur.valid_to > $1)
                union all
                select m.user_id, gr.role_id, gr.company_id, gr.valid_from, gr.valid_to, 'group:' || g.code from iam.user_group_roles gr
                join iam.user_groups g on g.id = gr.group_id and not g.is_deleted and g.is_active
                join iam.user_group_members m on m.group_id = gr.group_id
                where gr.valid_from <= $1 and (gr.valid_to is null or gr.valid_to > $1)
            )
            select h.user_id, p.code, h.role_id, ro.code, h.company_id, h.valid_from, h.valid_to, h.via from held h
            join iam.users u on u.id = h.user_id and not u.is_deleted and not u.is_system and u.status <> 'archived'
            join iam.roles ro on ro.id = h.role_id and not ro.is_deleted and ro.is_active
            join iam.role_permissions rp on rp.role_id = h.role_id
            join iam.permissions p on p.id = rp.permission_id and p.retired_at is null and p.code = any($2)
            """, r => (User: r.GetGuid(0), Holding: new SodHolding(r.GetString(1), r.GetGuid(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.GetFieldValue<DateOnly>(5),
                r.IsDBNull(6) ? null : r.GetFieldValue<DateOnly>(6), true, r.GetString(7))), ct, today, codes).ConfigureAwait(false);
        var conflicts = rows.GroupBy(r => r.User)
            .SelectMany(g => SodRuleSet.UserConflicts(rules, [.. g.Select(x => x.Holding)], today, onlyNew: false).Select(conflict => (User: g.Key, Conflict: conflict)))
            .ToList();
        if (conflicts.Count == 0)
        {
            return [];
        }

        var users = (await ApiClientService.ReadAsync(c, tx, "select id, display_name, username, status from iam.users where id = any($1)",
            r => (Id: r.GetGuid(0), Name: r.GetString(1), Username: r.GetString(2), Status: r.GetString(3)), ct, (object)conflicts.Select(x => x.User).Distinct().ToArray()).ConfigureAwait(false))
            .ToDictionary(u => u.Id);
        // Review S1.63c L5: an acknowledgement belongs to the rule's code and sides, so a new version of the rule (its name or severity changed) keeps it;
        // a rule whose sides changed is a different conflict and asks again.
        var acknowledged = (await ApiClientService.ReadAsync(c, tx, """
            select distinct on (r.code, f.left_code, f.right_code, f.user_id) r.code, f.left_code, f.right_code, f.user_id, f.created_at, f.note
            from iam.sod_findings f join iam.sod_rules r on r.id = f.rule_id
            where f.kind = 'report' and f.outcome = 'acknowledged' and r.code = any($1)
            order by r.code, f.left_code, f.right_code, f.user_id, f.created_at desc
            """, r => (Code: r.GetString(0), Left: r.GetString(1), Right: r.GetString(2), User: r.GetGuid(3), At: r.GetFieldValue<DateTimeOffset>(4), Note: r.IsDBNull(5) ? null : r.GetString(5)), ct,
            (object)rules.Select(r => r.Code).Distinct().ToArray()).ConfigureAwait(false)).ToDictionary(a => (a.Code, a.Left, a.Right, a.User));
        return [.. conflicts
            .Select(x =>
            {
                var user = users[x.User];
                var ack = acknowledged.TryGetValue((x.Conflict.Rule.Code, x.Conflict.Rule.Left, x.Conflict.Rule.Right, x.User), out var a) ? a : default;
                return new SodConflictLine(x.User, user.Name, user.Username, user.Status, x.Conflict.Rule.Id, x.Conflict.Rule.Code, x.Conflict.Rule.Name, x.Conflict.Rule.Severity,
                    x.Conflict.Rule.Left, x.Conflict.Left!.RoleCode, x.Conflict.Left.Via, x.Conflict.Rule.Right, x.Conflict.Right!.RoleCode, x.Conflict.Right.Via, x.Conflict.CompanyId,
                    ack == default ? null : ack.At, ack == default ? null : ack.Note);
            })
            .OrderBy(l => l.DisplayName, StringComparer.CurrentCulture).ThenBy(l => l.RuleCode, StringComparer.Ordinal)];
    }

    public async Task<SodImpactView?> ImpactAsync(string? scope, string? left, string? right, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SodPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await using var c = await IdentityDb.OpenAsync(tenant.DataSource, cancellationToken).ConfigureAwait(false);
        return await ImpactOfAsync(c, null, scope, left, right, Today(clock.UtcNow), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What a user-scope rule would meet today (review S1.63c M1): the active roles that alone hold both sides (under a block rule nobody could be given them
    /// again) and how many people hold both sides now. Read only; a document rule or an incomplete pair meets nothing here.
    /// </summary>
    internal static async Task<SodImpactView> ImpactOfAsync(NpgsqlConnection c, NpgsqlTransaction? tx, string? scope, string? left, string? right, DateOnly today, CancellationToken ct)
    {
        if (scope != SodRule.UserScope || string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right) || left == right)
        {
            return new SodImpactView([], 0);
        }

        var roles = await ApiClientService.ReadAsync(c, tx, """
            select ro.id, ro.code, ro.name_i18n::text, ro.baseline_code is not null from iam.roles ro
            where not ro.is_deleted and ro.is_active
              and (select count(distinct p.code) from iam.role_permissions rp join iam.permissions p on p.id = rp.permission_id and p.retired_at is null
                   where rp.role_id = ro.id and p.code in ($1, $2)) = 2
            order by ro.code
            """, r => new SodImpactRole(r.GetGuid(0), r.GetString(1), SodStore.Names(r.GetString(2)), r.GetBoolean(3)), ct, left, right).ConfigureAwait(false);
        var rule = new SodRule(Guid.Empty, "proposed", new Dictionary<string, string>(), SodRule.Block, SodRule.UserScope, left, right, today, null);
        var people = (await ConflictReportAsync(c, tx, today, ct, [rule]).ConfigureAwait(false)).Select(l => l.UserId).Distinct().Count();
        return new SodImpactView(roles, people);
    }

    public Task<AccessResult> AcknowledgeAsync(Guid ruleId, Guid userId, string? note, CancellationToken cancellationToken) =>
        RunAsync(SodPermissions.Manage, async (c, tx, now, by) =>
        {
            if (string.IsNullOrWhiteSpace(note))
            {
                return AccessResult.Invalid(ReasonRequired);
            }

            var line = (await InCoveredAsync(caller, SodPermissions.Manage, await ConflictReportAsync(c, tx, Today(now), cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false)).FirstOrDefault(l => l.RuleId == ruleId && l.UserId == userId);
            if (line is null)
            {
                return AccessResult.Invalid(SodCodes.ErrorNoConflict);
            }

            var rule = (await SodStore.RulesOnAsync(c, tx, Today(now), cancellationToken).ConfigureAwait(false)).Single(r => r.Id == ruleId);
            await SodStore.WriteAsync(c, tx, [new SodFindingDraft(rule, userId, SodStore.FindingReport, SodStore.Acknowledged, line.CompanyId, null, null, null,
                new { left_role = line.LeftRole, left_via = line.LeftVia, right_role = line.RightRole, right_via = line.RightVia }, note.Trim())], by, now, cancellationToken).ConfigureAwait(false);
            await AccessDb.RaiseAsync(c, tx, SodCodes.EventConflictAcknowledged, "iam.sod_rule", ruleId, by, now, new { code = rule.Code, user_id = userId, note = note.Trim() }, cancellationToken).ConfigureAwait(false);
            return AccessResult.Done(ruleId);
        }, cancellationToken);
}
