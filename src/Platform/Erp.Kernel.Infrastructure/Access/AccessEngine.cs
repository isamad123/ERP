using System.Linq.Expressions;
using System.Reflection;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Application.Tenancy;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Npgsql;
using NpgsqlTypes;

namespace Erp.Kernel.Infrastructure.Access;

/// <summary>
/// The one authorization engine (FR-HRM-ROL-02, spec 02 BR "every permission decision uses the same engine"): may the
/// current user do an action, which rows may they see or change, and what may they do with each field. Generated
/// endpoints, hand-written services, exports and later reports, AI and mobile all ask this service.
/// <para>
/// Rules (slice S1.06 rulings Q4, A): permissions are the union of the roles valid today (own and group assignments);
/// a row is visible when a role granting <c>resource.action</c>, assigned for the row's company or for all companies,
/// has a data scope covering it (no scope: nothing, deny by default); a table without locating columns needs the
/// permission only; for a field the most open access among those roles wins.
/// </para>
/// <para>
/// The user's roles are read fresh on every request in one round trip (ruling D), so a change applies on the next call
/// on every API server; dates come from the injected clock.
/// </para>
/// </summary>
/// <para>
/// A background job acting as the job actor (slice S1.11 ruling Q4, R-009) gets exactly the permissions its manifest
/// declares, with scope "all" and no field rights, instead of roles read from the database (<see cref="Jobs.JobRunContext"/>).
/// </para>
/// <para>
/// A phone's queued action is judged at its capture date (slice S1.61b, FR-HRM-OFF-04): the receipt filter sets <see cref="Application.Sync.AccessAsOf"/> before the
/// first check, and the roles, data scope and field rules of the request are then those valid on that date.
/// </para>
public sealed class AccessEngine(ITenantConnectionProvider tenant, IClock clock, ICurrentActor actor, IWorkforceDirectory workforce, Jobs.JobRunContext? job = null, ApiClientContext? client = null,
    Application.Sync.AccessAsOf? asOf = null, SupportGrantContext? support = null, IPhoneFieldClosure? phone = null, FieldCopies? copies = null,
    IEnumerable<LeaverPermissions>? leavers = null)
    : IPermissionChecker, IDataScopeFilter, IFieldAccess, ICallerAccess, ICallerRoles
{
    private static readonly MethodInfo GuidContains = ContainsOf<Guid?>();
    private static readonly MethodInfo TextContains = ContainsOf<string?>();

    private Task<AccessSnapshot>? _snapshot;
    private WorkforcePosition? _position;
    private readonly Dictionary<string, IReadOnlyList<Guid>> _sets = new(StringComparer.Ordinal);

    /// <summary>The business date of the request: today (UTC date of the injected clock), or the capture date of a phone's queued action (S1.61b).</summary>
    public DateOnly Today => asOf?.Date ?? DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);

    internal Task<AccessSnapshot> SnapshotAsync(CancellationToken cancellationToken) => _snapshot ??= LoadAsync(cancellationToken);

    /// <summary>A snapshot given instead of the user's own (the effective-access viewer asks one role at a time, S1.74a, FR-ADM-ROL-05); never set for a request.</summary>
    internal AccessSnapshot? PresetSnapshot { get; init; }

    private async Task<AccessSnapshot> LoadAsync(CancellationToken cancellationToken)
    {
        if (PresetSnapshot is { } preset)
        {
            return preset;
        }

        asOf?.Freeze();
        if (job is { IsBound: true, Grant: { } grant })
        {
            return AccessSnapshot.ForGrant(grant);
        }

        // An API key acts with exactly its scopes (slice S1.27c): scope "all" and no field rights, never a user's roles.
        if (client is { IsBound: true })
        {
            return AccessSnapshot.ForGrant(client.Scopes);
        }

        // A support grant reads with exactly its permissions (slice S1.63b): never a role of the customer, never salary or restricted fields.
        if (support is { IsBound: true })
        {
            return AccessSnapshot.ForSupport(support.Permissions);
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AccessSnapshot.LoadAsync(connection, null, actor.UserId, Today, cancellationToken,
            (leavers ?? []).SelectMany(m => m.Codes).ToHashSet(StringComparer.Ordinal)).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ permissions

    public async ValueTask<bool> HasPermissionAsync(string permission, CancellationToken cancellationToken) =>
        (await SnapshotAsync(cancellationToken).ConfigureAwait(false)).Holds(permission);

    public async ValueTask<bool> HoldsAsync(string permission, CancellationToken cancellationToken) =>
        (await SnapshotAsync(cancellationToken).ConfigureAwait(false)).Holds(permission);

    public async ValueTask<bool> CoversCompanyAsync(string permission, Guid? companyId, CancellationToken cancellationToken) =>
        await SnapshotAsync(cancellationToken).ConfigureAwait(false) is var snapshot && snapshot.Granting(permission).Any(g => snapshot.Covers(g.Assignment, companyId));

    public async ValueTask<bool> CoversReachAsync(string permission, Guid? companyId, string? scopeKind, string? scopeDefinition, CancellationToken cancellationToken) =>
        (await SnapshotAsync(cancellationToken).ConfigureAwait(false)).CoversReach(permission, companyId, scopeKind, scopeDefinition);

    public async ValueTask<bool> CoversReachAsync(string permission, Guid? companyId, string? scopeKind, string? scopeDefinition, IReadOnlyCollection<FieldReach> fields, CancellationToken cancellationToken) =>
        (await SnapshotAsync(cancellationToken).ConfigureAwait(false)).CoversReach(permission, companyId, scopeKind, scopeDefinition, fields);

    /// <summary>Every permission the user holds today (for "cannot grant what you do not hold").</summary>
    public async Task<IReadOnlySet<string>> PermissionsAsync(CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Assignments.SelectMany(a => snapshot.Roles[a.RoleId].Permissions).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Every permission the user holds today with the companies it covers: null when a role granting it is assigned for all
    /// companies, else the companies of its assignments (slice S1.12b, S1.12 ruling Q9: the web shell shows or hides menus
    /// and buttons with it; every request is still checked here).
    /// </summary>
    public async Task<IReadOnlyList<PermissionGrantView>> GrantsAsync(CancellationToken cancellationToken)
    {
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var grants = new SortedDictionary<string, HashSet<Guid>?>(StringComparer.Ordinal);
        foreach (var assignment in snapshot.Assignments)
        {
            if (!snapshot.Roles.TryGetValue(assignment.RoleId, out var role))
            {
                continue;
            }

            foreach (var code in role.Permissions)
            {
                if (assignment.CompanyId is not { } company)
                {
                    grants[code] = null;
                }
                else if (!grants.TryGetValue(code, out var companies))
                {
                    grants[code] = [company];
                }
                else
                {
                    companies?.Add(company);
                }
            }
        }

        return grants.Select(g => new PermissionGrantView(g.Key, g.Value?.Order().ToList())).ToList();
    }

    /// <summary>The roles the user holds today, own and through groups (slice S1.12c: views shared with a role, ruling Q12).</summary>
    public async Task<IReadOnlySet<Guid>> RoleIdsAsync(CancellationToken cancellationToken) =>
        (await SnapshotAsync(cancellationToken).ConfigureAwait(false)).Assignments.Select(a => a.RoleId).ToHashSet();

    /// <summary>The roles that grant the action, each with the rows it covers by itself (S1.81b). The synthetic role of a job, a key or a support grant has no code and is left out.</summary>
    public async ValueTask<IReadOnlyList<CallerRole<T>>> GrantingAsync<T>(ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(target);
        var grants = (await SnapshotAsync(cancellationToken).ConfigureAwait(false)).Granting(target.Resource + "." + action)
            .Where(g => g.Assignment.RoleId != AccessSnapshot.JobGrantRoleId).ToList();
        if (grants.Count == 0)
        {
            return [];
        }

        var codes = new Dictionary<Guid, string>();
        await using (var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var command = new NpgsqlCommand("select id, code from iam.roles where id = any($1)", connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = grants.Select(g => g.Assignment.RoleId).Distinct().ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                codes[reader.GetGuid(0)] = reader.GetString(1);
            }
        }

        var roles = new List<CallerRole<T>>();
        foreach (var role in grants.Where(g => codes.ContainsKey(g.Assignment.RoleId)).GroupBy(g => g.Assignment.RoleId))
        {
            roles.Add(new CallerRole<T>(codes[role.Key], await GrantsPredicateAsync(target, [.. role], source, cancellationToken).ConfigureAwait(false)));
        }

        return roles;
    }

    // ------------------------------------------------------------------ data scopes

    public async ValueTask<IQueryable<T>> ApplyAsync<T>(IQueryable<T> query, ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        var predicate = await PredicateAsync(target, action, source, cancellationToken).ConfigureAwait(false);
        return predicate is null ? query : query.Where(predicate);
    }

    public async ValueTask<bool> AllowsAsync<T>(T row, ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Via is { } via)
        {
            var grants = (await SnapshotAsync(cancellationToken).ConfigureAwait(false)).Granting(target.Resource + "." + action).ToList();
            if (grants.Count == 0)
            {
                return false;
            }

            var parent = await via.ParentPredicateAsync(new ParentPredicates(this, target.ScopeResource, grants, cancellationToken)).ConfigureAwait(false);
            return await via.AllowsAsync(row, parent, SourceOf(source), cancellationToken).ConfigureAwait(false);
        }

        var predicate = await PredicateAsync(target, action, source, cancellationToken).ConfigureAwait(false);
        return predicate is null || predicate.Compile()(row);
    }

    /// <summary>The row filter for the user, resource and action; null means every row (no filter needed).</summary>
    public async Task<Expression<Func<T, bool>>?> PredicateAsync<T>(ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(target);
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var grants = snapshot.Granting(target.Resource + "." + action).ToList();
        if (target.Resource == "org.companies" && action == "create")
        {
            // Adding a company is a change of the whole customer: a role for the only company covers it, and the rule about the second company then answers with its own reason (R-2981).
            grants = grants.ConvertAll(g => snapshot.Covers(g.Assignment, null) ? (g.Assignment with { CompanyId = null }, g.Role) : g);
        }
        else if (OnlyByUser(target))
        {
            // Rows about accounts (R-3345): a role for the only company covers everybody; a new account belongs to nobody yet, so the permission decides.
            grants = grants.ConvertAll(g => action == "create" || snapshot.Covers(g.Assignment, null) ? (g.Assignment with { CompanyId = null }, g.Role) : g);
        }

        return await GrantsPredicateAsync(target, grants, source, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A table that says whose account a row is about, and no company or employee: its people decide which company it belongs to (<see cref="PeopleReach"/>).</summary>
    private static bool OnlyByUser<T>(ScopeTarget<T> target)
        where T : class =>
        target.Locators.Count > 0 && target.Locators.Keys.All(k => k == ScopeDimension.User);

    /// <summary>The rows the given grants open together (null: every row; deny by default when none).</summary>
    private async Task<Expression<Func<T, bool>>?> GrantsPredicateAsync<T>(ScopeTarget<T> target, List<(Assignment Assignment, RoleRules Role)> grants, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class
    {
        var e = Expression.Parameter(typeof(T), "e");
        if (grants.Count == 0)
        {
            return Expression.Lambda<Func<T, bool>>(Expression.Constant(false), e);
        }

        if (!target.IsScoped)
        {
            return null;
        }

        if (target.Via is { } via)
        {
            // Located through the parent (scope: {via: column}): the child's resource and action pick the grants and their
            // scopes; the parent's locators place the rows (review S1.06 finding 1).
            var parent = await via.ParentPredicateAsync(new ParentPredicates(this, target.ScopeResource, grants, cancellationToken)).ConfigureAwait(false);
            if (parent is { Body: ConstantExpression { Value: false } })
            {
                return Expression.Lambda<Func<T, bool>>(Expression.Constant(false), e);
            }

            return via.Compose(parent, SourceOf(source));
        }

        var clause = await ClauseAsync(target, target.ScopeResource, grants, e, cancellationToken).ConfigureAwait(false);
        return clause is null ? null : Expression.Lambda<Func<T, bool>>(clause, e);
    }

    /// <summary>
    /// The OR of the grants' clauses over a directly located target; null when a grant opens every row. The data scope
    /// of each grant is the one its role sets for <paramref name="resource"/> (deny by default without one).
    /// </summary>
    private async Task<Expression?> ClauseAsync<T>(ScopeTarget<T> target, string resource, IEnumerable<(Assignment Assignment, RoleRules Role)> grants, ParameterExpression e, CancellationToken cancellationToken)
        where T : class
    {
        var builder = new PredicateBuilder<T>(this, target, e);
        Expression? any = null;
        foreach (var (assignment, role) in grants)
        {
            var scope = role.ScopeFor(resource);
            if (scope is null)
            {
                continue; // deny by default: a role without a scope for a scoped resource adds no rows
            }

            var clause = await builder.GrantAsync(assignment.CompanyId, scope, cancellationToken).ConfigureAwait(false);
            if (clause is ConstantExpression { Value: true })
            {
                return null;
            }

            if (clause is ConstantExpression { Value: false })
            {
                continue;
            }

            any = any is null ? clause : Expression.OrElse(any, clause);
        }

        return any ?? Expression.Constant(false);
    }

    private static IScopeQuerySource SourceOf(IScopeQuerySource? source) =>
        source ?? throw new InvalidOperationException("A table located through its parent needs the caller's query source.");

    /// <summary>Builds a parent table's filter for the child's grants (double dispatch on the parent type).</summary>
    private sealed class ParentPredicates(AccessEngine engine, string resource, IReadOnlyList<(Assignment Assignment, RoleRules Role)> grants, CancellationToken cancellationToken)
        : IScopeParentPredicates
    {
        public async Task<LambdaExpression?> BuildAsync<TParent>(ScopeTarget<TParent> parent)
            where TParent : class
        {
            if (parent.Via is not null || !parent.IsScoped)
            {
                // The generator allows "via" only to a directly scoped parent; anything else matches nothing.
                return Expression.Lambda<Func<TParent, bool>>(Expression.Constant(false), Expression.Parameter(typeof(TParent), "p"));
            }

            var p = Expression.Parameter(typeof(TParent), "p");
            var clause = await engine.ClauseAsync(parent, resource, grants, p, cancellationToken).ConfigureAwait(false);
            return clause is null ? null : Expression.Lambda<Func<TParent, bool>>(clause, p);
        }
    }

    // ------------------------------------------------------------------ field security

    public async ValueTask<FieldAccessMap> ForAsync(FieldCatalog catalog, string action, Guid? companyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var granting = snapshot.Granting(catalog.Resource + "." + action).ToList();
        var roles = granting
            .Where(g => g.Assignment.CompanyId is null || companyId is null || g.Assignment.CompanyId == companyId)
            .Select(g => g.Role)
            .Distinct()
            .ToList();

        // No role covers that company: the row is outside the caller's scope and the data-scope check refuses the write
        // (403 out of scope); judging its fields by the caller's other roles keeps that the answer, not a field error.
        // Reading is different: no scope check follows in a reader that judges a whole company, so what has a class stays closed (S1.84b, R-2297).
        var map = roles.Count > 0 ? Merge(catalog, roles)
            : Merge(catalog, granting.Select(g => g.Role).Distinct().ToList()) is var others && IsRead(action) ? Closed(catalog, others) : others;
        if (IsRead(action) && RowCopiesOf(catalog) is { } byRow)
        {
            map = FieldAccessMap.Merge([map, WithClass(catalog, map, roles, byRow, null)]); // the upper bound: some rows copy a field without a class (R-3251)
        }

        return OnPhone(map, await PhoneClosedAsync(catalog, cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<FieldAccessMap> ForEveryRowAsync(FieldCatalog catalog, bool isScoped, string action, Guid? companyId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var roles = snapshot.Granting(catalog.Resource + "." + action)
            .Where(g => g.Assignment.CompanyId is null || g.Assignment.CompanyId == companyId)
            .Where(g => !isScoped || CoversEveryRow(g.Role.ScopeFor(catalog.Resource), companyId))
            .Select(g => g.Role)
            .Distinct()
            .ToList();
        return OnPhone(Merge(catalog, roles), await PhoneClosedAsync(catalog, cancellationToken).ConfigureAwait(false));
    }

    public async ValueTask<FieldAccessMap?> ForEveryRowGrantedAsync(FieldCatalog catalog, bool isScoped, string permission, string scopeResource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var roles = snapshot.Granting(permission)
            .Where(g => g.Assignment.CompanyId is null)
            .Where(g => !isScoped || CoversEveryRow(g.Role.ScopeFor(scopeResource), null))
            .Select(g => g.Role)
            .Distinct()
            .ToList();
        return roles.Count == 0 ? null : OnPhone(Merge(catalog, roles), await PhoneClosedAsync(catalog, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>A scope that lets through every row of the company: "all", or "companies" naming it, with no conditions.</summary>
    private static bool CoversEveryRow(ScopeRule? scope, Guid? companyId) =>
        scope is { Conditions.Count: 0 }
        && (scope.Kind == ScopeRule.All || (scope.Kind == ScopeRule.Companies && companyId is { } company && scope.Ids.Contains(company)));

    /// <summary>
    /// Field access per stored row (review S1.06 finding 3, CR-025): one part per assignment granting the action, with the
    /// rows its scope covers and the fields as its role alone sees them. When every part covers every row, or every part
    /// sees the fields alike, the answer is uniform and costs no query.
    /// </summary>
    public async ValueTask<FieldAccessPlan<T>> PlanAsync<T>(FieldCatalog catalog, ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(target);
        var snapshot = await SnapshotAsync(cancellationToken).ConfigureAwait(false);
        var grants = snapshot.Granting(catalog.Resource + "." + action).DistinctBy(g => (g.Assignment.RoleId, g.Assignment.CompanyId)).ToList();
        if (grants.Count == 0)
        {
            return new FieldAccessPlan<T>(Merge(catalog, []), []);
        }

        var reading = IsRead(action); // a change is refused by its own scope check, with its own words
        var closed = await PhoneClosedAsync(catalog, cancellationToken).ConfigureAwait(false);
        var parts = new List<FieldAccessPart<T>>();
        foreach (var grant in grants)
        {
            var map = Merge(catalog, [grant.Role]);
            var covers = target.IsScoped ? await GrantsPredicateAsync(target, [grant], source, cancellationToken).ConfigureAwait(false) : null;
            if (covers is { Body: ConstantExpression { Value: false } })
            {
                continue; // this assignment opens no row
            }

            if (reading && source is not null && RowCopiesOf(catalog) is { } byRow)
            {
                parts.AddRange(ByFieldCopied(catalog, grant.Role, map, covers, byRow, source, closed));
                continue;
            }

            parts.Add(new FieldAccessPart<T>(covers, OnPhone(map, closed), ThroughParent: target.Via is not null));
        }

        if (parts.Count == 0)
        {
            // No assignment opens a row: the scope check answers for the row (403 or not found), not the field rules.
            var all = OnPhone(Merge(catalog, grants.Select(g => g.Role).Distinct().ToList()), closed);
            return new FieldAccessPlan<T>(reading ? Closed(catalog, all) : all, []);
        }

        if (parts.TrueForAll(p => p.Covers is null))
        {
            return FieldAccessPlans.Same<T>(FieldAccessMap.Merge(parts.Select(p => p.Map).ToList()));
        }

        // The parts stay with a uniform answer: a reader that closes uncovered rows still needs to know which rows they cover (S1.84a, R-2285).
        return new FieldAccessPlan<T>(parts.TrueForAll(p => p.Map.SameAs(parts[0].Map)) ? parts[0].Map : null, parts, uncovered: reading ? Closed(catalog, FieldAccessMap.Merge(parts.Select(p => p.Map).ToList())) : null);
    }

    /// <summary>The rule of a table whose rows each copy one field of another (R-3251), once the customer classed one of those fields; else null.</summary>
    private RowCopies? RowCopiesOf(FieldCatalog catalog) =>
        copies?.ByRow.FirstOrDefault(c => c.CopyResource == catalog.Resource) is { } rule && FieldClassOverlay.Current?.KeysOf(rule.Resource).Count > 0 ? rule : null;

    /// <summary>
    /// The part of one role split by the class of the field a row copies (R-3251): the value of a change of the workplace is not closed because the customer classed the grade. Together the pieces cover the same
    /// rows as before.
    /// </summary>
    private static IEnumerable<FieldAccessPart<T>> ByFieldCopied<T>(FieldCatalog catalog, RoleRules role, FieldAccessMap map, Expression<Func<T, bool>>? covers, RowCopies rule, IScopeQuerySource source,
        IReadOnlyCollection<string> closedOnPhone)
        where T : class
    {
        var overlay = FieldClassOverlay.Current!;
        var classed = overlay.KeysOf(rule.Resource);
        foreach (var group in classed.GroupBy(k => overlay.ClassOf(rule.Resource, k), StringComparer.Ordinal))
        {
            var closed = group.Key == "salary" ? closedOnPhone : [.. closedOnPhone.Except(rule.CopyKeys, StringComparer.Ordinal)];
            yield return new FieldAccessPart<T>(And(covers, (Expression<Func<T, bool>>)rule.Rows([.. group], source)), OnPhone(WithClass(catalog, map, [role], rule, group.Key), closed), ThroughParent: true);
        }

        var others = (Expression<Func<T, bool>>)rule.Rows(classed, source);
        yield return new FieldAccessPart<T>(And(covers, Expression.Lambda<Func<T, bool>>(Expression.Not(others.Body), others.Parameters)),
            OnPhone(WithClass(catalog, map, [role], rule, null), [.. closedOnPhone.Except(rule.CopyKeys, StringComparer.Ordinal)]), ThroughParent: true);
    }

    /// <summary>The access with the columns that hold the copy judged as a field of that class.</summary>
    private static FieldAccessMap WithClass(FieldCatalog catalog, FieldAccessMap map, List<RoleRules> roles, RowCopies rule, string? fieldClass)
    {
        var levels = new Dictionary<string, FieldAccessLevel>(map.Levels, StringComparer.Ordinal);
        foreach (var key in rule.CopyKeys)
        {
            levels[key] = roles.Count == 0 ? FieldAccessLevel.Hidden : roles.Max(r => r.FieldLevel(catalog.Resource, key, fieldClass));
        }

        return new FieldAccessMap(levels);
    }

    private static Expression<Func<T, bool>> And<T>(Expression<Func<T, bool>>? first, Expression<Func<T, bool>> second) =>
        first is null ? second : Expression.Lambda<Func<T, bool>>(Expression.AndAlso(new Rebind(first.Parameters[0], second.Parameters[0]).Visit(first.Body), second.Body), second.Parameters);

    /// <summary>What the customer made pay and this phone may not see yet (R-3190). For every action, not only reading: what the phone was not shown it cannot change either.</summary>
    private ValueTask<IReadOnlyCollection<string>> PhoneClosedAsync(FieldCatalog catalog, CancellationToken cancellationToken) =>
        phone is null ? ValueTask.FromResult<IReadOnlyCollection<string>>([]) : phone.ClosedAsync(catalog.Resource, cancellationToken);

    /// <summary>The access with those fields hidden, whatever the roles say. The answer belongs to this request: the engine lives for one request and keeps no map beyond it.</summary>
    private static FieldAccessMap OnPhone(FieldAccessMap map, IReadOnlyCollection<string> closed)
    {
        if (closed.Count == 0)
        {
            return map;
        }

        var levels = new Dictionary<string, FieldAccessLevel>(map.Levels, StringComparer.Ordinal);
        foreach (var key in closed)
        {
            levels[key] = FieldAccessLevel.Hidden;
        }

        return new FieldAccessMap(levels);
    }

    private static bool IsRead(string action) => action == "read" || action.StartsWith("read_", StringComparison.Ordinal);

    /// <summary>The access with every field that has a class hidden, for a row outside every reading role (S1.84b, R-2297).</summary>
    private static FieldAccessMap Closed(FieldCatalog catalog, FieldAccessMap access)
    {
        var classed = catalog.Fields.Where(f => f.FieldClass is not null).Select(f => f.Key).Concat(FieldClassOverlay.Current?.CustomKeys(catalog.Resource) ?? []).ToHashSet(StringComparer.Ordinal);
        return new FieldAccessMap(access.Levels.ToDictionary(l => l.Key, l => classed.Contains(l.Key) ? FieldAccessLevel.Hidden : l.Value, StringComparer.Ordinal));
    }

    /// <summary>The fields of a resource as the given roles see them together (most open wins, Q4).</summary>
    internal static FieldAccessMap Merge(FieldCatalog catalog, IReadOnlyCollection<RoleRules> roles)
    {
        var levels = new Dictionary<string, FieldAccessLevel>(StringComparer.Ordinal);
        foreach (var field in catalog.Fields)
        {
            levels[field.Key] = roles.Count == 0 ? FieldAccessLevel.Hidden : roles.Max(r => r.FieldLevel(catalog.Resource, field.Key, field.FieldClass, field.DesignClass));
        }

        // Custom fields with their own rule in any of the roles (FR-KRN-MET-02), and those an administrator gave a class (FR-ADM-SEC-05, S1.74a): their class rules apply.
        var overlay = FieldClassOverlay.Current;
        var customKeys = roles.SelectMany(r => r.Fields.Keys)
            .Where(k => k.Resource == catalog.Resource && k.Field.StartsWith(FieldAccessMap.CustomPrefix, StringComparison.Ordinal))
            .Select(k => k.Field)
            .Concat(overlay?.CustomKeys(catalog.Resource) ?? [])
            .Distinct(StringComparer.Ordinal);
        foreach (var key in customKeys)
        {
            var given = overlay?.ClassOf(catalog.Resource, key);
            levels[key] = roles.Count == 0 ? FieldAccessLevel.Hidden : roles.Max(r => r.FieldLevel(catalog.Resource, key, given));
        }

        return new FieldAccessMap(levels);
    }

    // ------------------------------------------------------------------ id sets (workforce answers, read once per request)

    internal async Task<WorkforcePosition> PositionAsync(CancellationToken cancellationToken) =>
        _position ??= await workforce.PositionOfUserAsync(actor.UserId, Today, cancellationToken).ConfigureAwait(false);

    internal Guid UserId => actor.UserId;

    internal async Task<IReadOnlyList<Guid>> SetAsync(string key, Func<Task<IReadOnlyList<Guid>>> load)
    {
        if (!_sets.TryGetValue(key, out var set))
        {
            set = await load().ConfigureAwait(false);
            _sets[key] = set;
        }

        return set;
    }

    internal Task<IReadOnlyList<Guid>> DirectReportsAsync(CancellationToken ct) =>
        SetAsync("team", async () => await workforce.DirectReportsAsync((await PositionAsync(ct).ConfigureAwait(false)).EmploymentIds.ToList(), Today, ct).ConfigureAwait(false));

    internal Task<IReadOnlyList<Guid>> SubtreeUnitsAsync(CancellationToken ct) =>
        SetAsync("subtree-units", async () => await DescendantsAsync((await PositionAsync(ct).ConfigureAwait(false)).OrgUnitIds, ct).ConfigureAwait(false));

    internal Task<IReadOnlyList<Guid>> SubtreeEmploymentsAsync(CancellationToken ct) =>
        SetAsync("subtree", async () => await workforce.InOrgUnitsAsync((await SubtreeUnitsAsync(ct).ConfigureAwait(false)).ToList(), Today, ct).ConfigureAwait(false));

    internal Task<IReadOnlyList<Guid>> UnitsAsync(IReadOnlyList<Guid> ids, bool children, CancellationToken ct) =>
        children ? SetAsync("units:" + Key(ids), () => DescendantsAsync(ids, ct)) : Task.FromResult(ids);

    internal Task<IReadOnlyList<Guid>> InOrgUnitsAsync(IReadOnlyList<Guid> units, CancellationToken ct) =>
        SetAsync("in-units:" + Key(units), () => workforce.InOrgUnitsAsync(units.ToList(), Today, ct));

    internal Task<IReadOnlyList<Guid>> InBranchesAsync(IReadOnlyList<Guid> branches, CancellationToken ct) =>
        SetAsync("in-branches:" + Key(branches), () => workforce.InBranchesAsync(branches.ToList(), Today, ct));

    internal Task<IReadOnlyList<Guid>> InCompaniesAsync(IReadOnlyList<Guid> companies, CancellationToken ct) =>
        SetAsync("in-companies:" + Key(companies), () => workforce.InCompaniesAsync(companies.ToList(), ct));

    internal Task<IReadOnlyList<Guid>> PersonsOfAsync(IReadOnlyList<Guid> employments, CancellationToken ct) =>
        SetAsync("persons:" + Key(employments), () => workforce.PersonsOfAsync(employments.ToList(), ct));

    internal Task<IReadOnlyList<Guid>> UsersOfAsync(IReadOnlyList<Guid> companies, CancellationToken ct) =>
        SetAsync("users-of:" + Key(companies), async () =>
        {
            await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            return await PeopleReach.UsersAsync(connection, companies, UserId, Today, ct).ConfigureAwait(false);
        });

    private static string Key(IReadOnlyList<Guid> ids) => string.Join(',', ids.Order());

    /// <summary>
    /// The org units and every unit below them in the reporting hierarchies, as of today (org.org_unit_links, a kernel
    /// table). UNION (not UNION ALL) makes the recursion stop even if links form a cycle (cycle check: S1.14).
    /// </summary>
    private async Task<IReadOnlyList<Guid>> DescendantsAsync(IReadOnlyList<Guid> roots, CancellationToken cancellationToken)
    {
        if (roots.Count == 0)
        {
            return [];
        }

        await using var connection = (NpgsqlConnection)await tenant.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            with recursive tree(unit_id) as (
                select unnest($1::uuid[])
                union
                select l.unit_id from org.org_unit_links l
                join org.org_hierarchies h on h.id = l.hierarchy_id and h.kind = 'reporting'
                join tree t on l.parent_unit_id = t.unit_id
                where l.valid_from <= $2 and (l.valid_to is null or l.valid_to > $2)
            )
            select unit_id from tree
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = roots.ToArray() });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Date, Value = Today });
        var units = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            units.Add(reader.GetGuid(0));
        }

        return units;
    }

    private static MethodInfo ContainsOf<TItem>() =>
        typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(Enumerable.Contains) && m.GetParameters().Length == 2)
            .MakeGenericMethod(typeof(TItem));

    /// <summary>A set of ids the query reads as one parameter (EF Core turns the field access into <c>= any(@p)</c>).</summary>
    private sealed class IdSet(IEnumerable<Guid> ids)
    {
        public readonly Guid?[] Values = ids.Select(i => (Guid?)i).Distinct().ToArray();
    }

    private sealed class TextSet(IEnumerable<string> values)
    {
        public readonly string?[] Values = values.Select(v => (string?)v).ToArray();
    }

    /// <summary>Turns one grant (assignment company + data scope) into a filter over the table's locating columns.</summary>
    private sealed class PredicateBuilder<T>(AccessEngine engine, ScopeTarget<T> target, ParameterExpression e)
        where T : class
    {
        private static readonly Expression True = Expression.Constant(true);
        private static readonly Expression False = Expression.Constant(false);

        private bool Has(ScopeDimension dimension) => target.Locators.ContainsKey(dimension);

        private Expression Match(ScopeDimension dimension, List<Guid> ids)
        {
            if (ids.Count == 0)
            {
                return False;
            }

            var locator = target.Locators[dimension];
            var body = new Rebind(locator.Parameters[0], e).Visit(locator.Body);
            var set = Expression.Field(Expression.Constant(new IdSet(ids)), nameof(IdSet.Values));
            return Expression.Call(GuidContains, set, body);
        }

        private static Expression And(Expression a, Expression b) =>
            a == False || b == False ? False : a == True ? b : b == True ? a : Expression.AndAlso(a, b);

        private static Expression Or(Expression a, Expression b) =>
            a == True || b == True ? True : a == False ? b : b == False ? a : Expression.OrElse(a, b);

        public async Task<Expression> GrantAsync(Guid? assignmentCompany, ScopeRule scope, CancellationToken ct)
        {
            // One's own rows stay one's own whatever company the role is for: no list of people is read for them.
            var ownOnly = scope.Kind == ScopeRule.Own && OnlyByUser(target);
            var company = assignmentCompany is { } c && !ownOnly ? await CompaniesAsync([c], noDimension: True, ct).ConfigureAwait(false) : True;
            if (company == False)
            {
                return False;
            }

            var kind = await KindAsync(scope, ct).ConfigureAwait(false);
            return And(And(company, kind), Conditions(scope));
        }

        private async Task<Expression> KindAsync(ScopeRule scope, CancellationToken ct)
        {
            switch (scope.Kind)
            {
                case ScopeRule.All:
                    return True;
                case ScopeRule.Own:
                {
                    var me = await engine.PositionAsync(ct).ConfigureAwait(false);
                    var own = False;
                    if (Has(ScopeDimension.Employment))
                    {
                        own = Or(own, Match(ScopeDimension.Employment, me.EmploymentIds.ToList()));
                    }

                    if (Has(ScopeDimension.Person))
                    {
                        own = Or(own, Match(ScopeDimension.Person, me.PersonIds.ToList()));
                    }

                    if (Has(ScopeDimension.User))
                    {
                        own = Or(own, Match(ScopeDimension.User, [engine.UserId]));
                    }

                    return own;
                }

                case ScopeRule.DirectTeam:
                    return await PeopleAsync(await engine.DirectReportsAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                case ScopeRule.Subtree:
                    if (Has(ScopeDimension.Employment) || Has(ScopeDimension.Person))
                    {
                        return await PeopleAsync(await engine.SubtreeEmploymentsAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                    }

                    return Has(ScopeDimension.OrgUnit) ? Match(ScopeDimension.OrgUnit, (await engine.SubtreeUnitsAsync(ct).ConfigureAwait(false)).ToList()) : False;
                case ScopeRule.OrgUnits:
                {
                    var units = await engine.UnitsAsync(scope.Ids, scope.IncludeChildren, ct).ConfigureAwait(false);
                    return Has(ScopeDimension.OrgUnit)
                        ? Match(ScopeDimension.OrgUnit, units.ToList())
                        : await PeopleAsync(await engine.InOrgUnitsAsync(units, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                }

                case ScopeRule.Branches:
                    return Has(ScopeDimension.Branch)
                        ? Match(ScopeDimension.Branch, scope.Ids.ToList())
                        : await PeopleAsync(await engine.InBranchesAsync(scope.Ids, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                case ScopeRule.Companies:
                    return await CompaniesAsync(scope.Ids, noDimension: False, ct).ConfigureAwait(false);
                default:
                    return False;
            }
        }

        /// <summary>Rows of the given employments: by the employment column, else by the person column.</summary>
        private async Task<Expression> PeopleAsync(IReadOnlyList<Guid> employments, CancellationToken ct)
        {
            if (Has(ScopeDimension.Employment))
            {
                return Match(ScopeDimension.Employment, employments.ToList());
            }

            return Has(ScopeDimension.Person) ? Match(ScopeDimension.Person, (await engine.PersonsOfAsync(employments, ct).ConfigureAwait(false)).ToList()) : False;
        }

        /// <summary>
        /// Rows of the given companies: by the company column, else (person records) by the persons employed there, else (rows about an account) by the users of those companies (R-3345).
        /// <paramref name="noDimension"/> is the answer for tables that belong to no company (ruling A: the permission decides).
        /// </summary>
        private async Task<Expression> CompaniesAsync(IReadOnlyList<Guid> companies, Expression noDimension, CancellationToken ct)
        {
            if (Has(ScopeDimension.Company))
            {
                return Match(ScopeDimension.Company, companies.ToList());
            }

            if (Has(ScopeDimension.Person))
            {
                var employments = await engine.InCompaniesAsync(companies, ct).ConfigureAwait(false);
                return Match(ScopeDimension.Person, (await engine.PersonsOfAsync(employments, ct).ConfigureAwait(false)).ToList());
            }

            return OnlyByUser(target) ? Match(ScopeDimension.User, (await engine.UsersOfAsync(companies, ct).ConfigureAwait(false)).ToList()) : noDimension;
        }

        private Expression Conditions(ScopeRule scope)
        {
            var all = True;
            foreach (var condition in scope.Conditions)
            {
                if (!target.Attributes.TryGetValue(condition.Attribute, out var attribute))
                {
                    return False; // a condition the table cannot test never widens access
                }

                var body = new Rebind(attribute.Parameters[0], e).Visit(attribute.Body);
                var set = Expression.Field(Expression.Constant(new TextSet(condition.Values)), nameof(TextSet.Values));
                all = And(all, Expression.Call(TextContains, set, body));
            }

            return all;
        }
    }

    private sealed class Rebind(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
