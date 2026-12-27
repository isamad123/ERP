using System.Linq.Expressions;
using Erp.BuildingBlocks.Domain.Entities;

namespace Erp.BuildingBlocks.Application.Security;

/// <summary>
/// Answers whether the current user holds a permission (<c>module.resource.action</c>). Implemented by the identity
/// and access slices (S1.05, S1.06). No implementation is registered before then, so generated endpoints cannot run
/// without a real permission check.
/// </summary>
public interface IPermissionChecker
{
    ValueTask<bool> HasPermissionAsync(string permission, CancellationToken cancellationToken);
}

/// <summary>
/// Restricts reads to the rows the current user may see and checks writes against the same rules (data scopes: own,
/// direct team, subtree, org units, branches, companies, all; FR-KRN-IAM-12). Implemented by the access engine of
/// slice S1.06. Generated repositories pass every read and write through it; the action is the
/// permission action (read, create, update, delete).
/// </summary>
public interface IDataScopeFilter
{
    /// <summary>
    /// The query restricted to the rows in scope. <paramref name="source"/> gives the parent table of a target located
    /// through its parent (<see cref="ScopeTarget{T}.Via"/>); it may be null for other targets.
    /// </summary>
    ValueTask<IQueryable<T>> ApplyAsync<T>(IQueryable<T> query, ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class;

    /// <summary>True when the row (as it is in memory; its parent as stored) is inside the user's scope for the action.</summary>
    ValueTask<bool> AllowsAsync<T>(T row, ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class;
}

/// <summary>
/// Query roots of the caller's database context, for targets located through a parent table (design key
/// <c>scope: {via: column}</c>, review S1.06 finding 1) and for per-row field access (finding 3).
/// </summary>
public interface IScopeQuerySource
{
    IQueryable<T> Rows<T>()
        where T : class;

    Task<bool> AnyAsync<T>(IQueryable<T> query, CancellationToken cancellationToken);

    Task<List<Guid>> IdsAsync<T>(IQueryable<T> query, CancellationToken cancellationToken)
        where T : class, IEntity;
}

/// <summary>Builds the scope filter of a parent table for the grant or grants being evaluated (double dispatch on the parent type).</summary>
public interface IScopeParentPredicates
{
    /// <summary>The filter over the parent's rows; null means every parent row.</summary>
    Task<LambdaExpression?> BuildAsync<TParent>(ScopeTarget<TParent> parent)
        where TParent : class;
}

/// <summary>A table whose rows are located through a parent row (design key <c>scope: {via: column}</c>).</summary>
public abstract class ScopeVia<T>
    where T : class
{
    /// <summary>The parent's filter for the grant(s) the caller evaluates.</summary>
    public abstract Task<LambdaExpression?> ParentPredicateAsync(IScopeParentPredicates predicates);

    /// <summary>The child filter: rows whose parent passes <paramref name="parentPredicate"/> (null: every row).</summary>
    public abstract Expression<Func<T, bool>>? Compose(LambdaExpression? parentPredicate, IScopeQuerySource source);

    /// <summary>True when the stored parent of the row passes <paramref name="parentPredicate"/> (null: always).</summary>
    public abstract Task<bool> AllowsAsync(T row, LambdaExpression? parentPredicate, IScopeQuerySource source, CancellationToken cancellationToken);
}

/// <summary>Rows of <typeparamref name="T"/> located through the parent <typeparamref name="TParent"/> named by a foreign key.</summary>
public sealed class ScopeVia<T, TParent>(Expression<Func<T, Guid?>> foreignKey, ScopeTarget<TParent> parent) : ScopeVia<T>
    where T : class
    where TParent : class, IEntity
{
    private static readonly System.Reflection.MethodInfo Contains = typeof(Queryable).GetMethods()
        .Single(m => m.Name == nameof(Queryable.Contains) && m.GetParameters().Length == 2).MakeGenericMethod(typeof(Guid?));

    private readonly Func<T, Guid?> _key = foreignKey.Compile();

    public Expression<Func<T, Guid?>> ForeignKey { get; } = foreignKey;

    /// <summary>The parent's own locators (its resource name is not used: the child's resource and action decide).</summary>
    public ScopeTarget<TParent> Parent { get; } = parent;

    public override Task<LambdaExpression?> ParentPredicateAsync(IScopeParentPredicates predicates)
    {
        ArgumentNullException.ThrowIfNull(predicates);
        return predicates.BuildAsync(Parent);
    }

    public override Expression<Func<T, bool>>? Compose(LambdaExpression? parentPredicate, IScopeQuerySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (parentPredicate is null)
        {
            return null;
        }

        var ids = source.Rows<TParent>().Where((Expression<Func<TParent, bool>>)parentPredicate).Select(p => (Guid?)p.Id);
        var child = ForeignKey.Parameters[0];
        return Expression.Lambda<Func<T, bool>>(Expression.Call(Contains, ids.Expression, ForeignKey.Body), child);
    }

    public override async Task<bool> AllowsAsync(T row, LambdaExpression? parentPredicate, IScopeQuerySource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (parentPredicate is null)
        {
            return true;
        }

        if (_key(row) is not { } key)
        {
            return false;
        }

        var parents = source.Rows<TParent>().Where((Expression<Func<TParent, bool>>)parentPredicate).Where(p => p.Id == key);
        return await source.AnyAsync(parents, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The caller holds the permission but the row is outside their data scope (or a change would move it outside).
/// Answered 403 with <see cref="ErrorCode"/> (a localization key).
/// </summary>
public sealed class AccessDeniedException : Exception
{
    public const string OutOfScope = "errors.access.out_of_scope";

    /// <summary>The change is about the whole customer and the caller's right covers some companies only (S1.94, R-2860).</summary>
    public const string AllCompanies = "errors.access.all_companies";

    public AccessDeniedException()
        : this(OutOfScope)
    {
    }

    public AccessDeniedException(string errorCode)
        : base(errorCode) => ErrorCode = errorCode;

    public AccessDeniedException(string errorCode, Exception innerException)
        : base(errorCode, innerException) => ErrorCode = errorCode;

    public string ErrorCode { get; } = OutOfScope;
}

/// <summary>The dimensions a data scope can locate a row by (data-design key <c>scope</c>, CR-018).</summary>
public enum ScopeDimension
{
    Company,
    Branch,
    OrgUnit,
    Employment,
    Person,
    User,
}

/// <summary>
/// How rows of one table are located for data scopes: the resource name and, per dimension, the column that holds it
/// (generated from the data design). A target without locators is not scoped: the permission alone decides.
/// </summary>
public sealed class ScopeTarget<T>
    where T : class
{
    public ScopeTarget(string resource, IReadOnlyDictionary<ScopeDimension, Expression<Func<T, Guid?>>> locators, IReadOnlyDictionary<string, Expression<Func<T, string?>>> attributes, ScopeVia<T>? via = null)
    {
        Resource = resource;
        ScopeResource = resource;
        Locators = locators;
        Attributes = attributes;
        Via = via;
    }

    /// <summary>Set when rows are located through a parent row (design key <c>scope: {via: column}</c>); then there are no locators.</summary>
    public ScopeVia<T>? Via { get; }

    /// <summary>Resource name, for example <c>hrm.leave_requests</c>; permissions are <c>resource.action</c>.</summary>
    public string Resource { get; }

    public IReadOnlyDictionary<ScopeDimension, Expression<Func<T, Guid?>>> Locators { get; }

    /// <summary>Text columns attribute conditions may test, by column name (Q5: "equals / is one of").</summary>
    public IReadOnlyDictionary<string, Expression<Func<T, string?>>> Attributes { get; }

    public bool IsScoped => Locators.Count > 0 || Via is not null;

    /// <summary>The resource whose data scope of each role places the rows; the target's own unless it was made by <see cref="AskedBy"/>.</summary>
    public string ScopeResource { get; private init; }

    /// <summary>
    /// The same rows, asked by a permission of another resource (slice S1.84b, R-2288): the roles granting <paramref name="permission"/> count, each with the data scope it has for these rows.
    /// So a right to approve held in one company never joins the reading scope of another role.
    /// </summary>
    public ScopeTarget<T> AskedBy(string permission)
    {
        ArgumentException.ThrowIfNullOrEmpty(permission);
        return new ScopeTarget<T>(permission[..permission.LastIndexOf('.')], Locators, Attributes, Via) { ScopeResource = ScopeResource };
    }
}

/// <summary>Whether the caller may do something to a row, not only read it.</summary>
public static class DataScopeActions
{
    /// <summary>
    /// True when the caller may read the row and holds <paramref name="permission"/> for this row: through a role whose own company and data scope cover it (slice S1.84b, R-2288).
    /// <c>HasPermissionAsync</c> beside a reading scope is not enough: the right may come from a role for one company and the reading from a role for all.
    /// </summary>
    public static async ValueTask<bool> AllowsActionAsync<T>(this IDataScopeFilter scope, T row, ScopeTarget<T> target, string permission, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(target);
        return await scope.AllowsAsync(row, target, "read", source, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(row, target.AskedBy(permission), permission[(permission.LastIndexOf('.') + 1)..], source, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The query restricted to the rows <see cref="AllowsActionAsync"/> allows.</summary>
    public static async ValueTask<IQueryable<T>> ApplyActionAsync<T>(this IDataScopeFilter scope, IQueryable<T> query, ScopeTarget<T> target, string permission, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(target);
        var read = await scope.ApplyAsync(query, target, "read", source, cancellationToken).ConfigureAwait(false);
        return await scope.ApplyAsync(read, target.AskedBy(permission), permission[(permission.LastIndexOf('.') + 1)..], source, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The signed-in user (or reserved system user) whose id is written to created_by, updated_by and deleted_by.</summary>
public interface ICurrentActor
{
    Guid UserId { get; }
}

/// <summary>
/// The actor of a public, unauthenticated request (slice S1.66a, R-696): an endpoint that serves people who are not users (the careers page) puts
/// <see cref="SystemUserId"/> under <see cref="ItemKey"/> in the request's items before it calls a service, so rows it writes are created by the
/// system, never by a user; a request that carries a signed-in user is never affected. Nothing else sets the item.
/// </summary>
public static class PublicRequestActor
{
    public const string ItemKey = "erp.public_request_actor";

    /// <summary>The system user of every customer database (the provisioning seed's system user).</summary>
    public static readonly Guid SystemUserId = new("019a8a00-0000-7000-8000-000000000001");
}

/// <summary>
/// Field-level envelope encryption for <c>enc</c> columns (README "Types"; spec 03 section 3.3). Implemented with the
/// key service in S1.06/S1.07. Generated code stores and returns ciphertext only and never pretends to decrypt.
/// </summary>
public interface IFieldEncryptor
{
    byte[] Encrypt(ReadOnlySpan<byte> plaintext, string purpose);

    byte[] Decrypt(ReadOnlySpan<byte> ciphertext, string purpose);

    /// <summary>Blind index (<c>hmac</c> column) for exact-match lookup of an encrypted value.</summary>
    byte[] BlindIndex(ReadOnlySpan<byte> normalizedPlaintext, string purpose);
}

/// <summary>
/// The field encryptor of the bound customer (one data key per customer, slice S1.05 ruling P7). Async because the key
/// is read from the secret store on first use.
/// </summary>
public interface IFieldEncryptorProvider
{
    ValueTask<IFieldEncryptor> GetAsync(CancellationToken cancellationToken);
}

/// <summary>
/// What the signed-in caller holds, for rules such as "nobody can grant a permission they do not hold" (spec 02 BR) and
/// "a role given for company A grants nothing in company B" (slice S1.06 ruling A). Implemented by the access engine.
/// </summary>
public interface ICallerAccess
{
    /// <summary>True when a role the caller holds today grants the permission (in any company).</summary>
    ValueTask<bool> HoldsAsync(string permission, CancellationToken cancellationToken);

    /// <summary>
    /// True when the caller holds the permission through an assignment covering the company: one for that company or
    /// for all companies. A null company means "all companies", which only an all-companies assignment covers.
    /// </summary>
    ValueTask<bool> CoversCompanyAsync(string permission, Guid? companyId, CancellationToken cancellationToken);

    /// <summary>
    /// True when the caller holds the permission at least as widely as a role that would give it (review CR-210): through one assignment covering the
    /// company (null: all companies) whose data scope reaches at least the
    /// records of the scope given (kind and definition as stored in <c>iam.data_scopes</c>; a null kind opens no record).
    /// </summary>
    ValueTask<bool> CoversReachAsync(string permission, Guid? companyId, string? scopeKind, string? scopeDefinition, CancellationToken cancellationToken);

    /// <summary>
    /// As the check above, and every field the role would show is shown to the caller at least as openly by an assignment that covers the same company and records
    /// (slice S1.84b, R-2290, additive): what another role shows of other records, for example the caller's own, does not count.
    /// </summary>
    ValueTask<bool> CoversReachAsync(string permission, Guid? companyId, string? scopeKind, string? scopeDefinition, IReadOnlyCollection<FieldReach> fields, CancellationToken cancellationToken);
}

/// <summary>A field of the permission's resource and how openly a role would show it (slice S1.84b, R-2290).</summary>
public sealed record FieldReach(FieldInfo Field, FieldAccessLevel Level);

/// <summary>One role through which the caller holds a permission, and the rows its own data scope covers (null: every row).</summary>
public sealed record CallerRole<T>(string Code, Expression<Func<T, bool>>? Covers)
    where T : class;

/// <summary>
/// The caller's roles that grant an action, one by one (slice S1.81b, R-1949, additive), for a module whose own rules say what each role may see: a rule of one role is then never joined to
/// the data scope of another. A job, an API key and a support grant act without a role and get an empty list. Implemented by the access engine.
/// </summary>
public interface ICallerRoles
{
    ValueTask<IReadOnlyList<CallerRole<T>>> GrantingAsync<T>(ScopeTarget<T> target, string action, IScopeQuerySource? source, CancellationToken cancellationToken)
        where T : class;
}

/// <summary>
/// The access log of sensitive fields (FR-KRN-AUD-02, GHR-02, HRM-PRV-05; slice S1.07 Q6): one row per answer that showed
/// at least one salary, personal or restricted field unmasked. Written before the answer leaves the server; if it cannot
/// be written the request fails.
/// </summary>
public interface ISensitiveAccessLog
{
    /// <param name="resource">The table, for example <c>hrm.pay_results</c>.</param>
    /// <param name="entityId">The record for a single-record answer; null for a list.</param>
    /// <param name="fields">The sensitive field keys shown unmasked.</param>
    /// <param name="action"><c>view</c>, <c>export</c> or <c>print</c>.</param>
    /// <param name="rowCount">Rows in the answer.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task RecordAsync(string resource, Guid? entityId, IReadOnlyList<string> fields, string action, int rowCount, CancellationToken cancellationToken);

    /// <summary>
    /// The same row with why the viewer looked and what the view covered (slice S1.64c, R-976: every use of location evidence). Additive: an implementation that keeps no
    /// purpose records the plain row. Always written as its own row (never folded into a name list, R-600).
    /// </summary>
    /// <param name="resource">The table.</param>
    /// <param name="entityId">The record for a single-record answer; null for a list.</param>
    /// <param name="fields">The sensitive field keys shown unmasked.</param>
    /// <param name="action"><c>view</c>, <c>export</c> or <c>print</c>.</param>
    /// <param name="rowCount">Rows in the answer.</param>
    /// <param name="purpose">The viewer's own words, or null when the module asks for none.</param>
    /// <param name="viewScope">What the view covered as the module describes it (ids and dates only, never a value).</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task RecordAsync(string resource, Guid? entityId, IReadOnlyList<string> fields, string action, int rowCount, string? purpose, string? viewScope, CancellationToken cancellationToken) =>
        RecordAsync(resource, entityId, fields, action, rowCount, cancellationToken);
}
