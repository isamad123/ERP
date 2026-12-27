using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Documents;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Documents;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Documents;

/// <summary>
/// Who may see and change a vault entry (slice S1.24a, rulings Q2 and Q3; FR-HRM-DOC-01, GHR-02): the read permission and data scope of the grant on the table, then
/// the field class of the entry's type through field security (a role whose rules hide the class never sees papers of such a type), and the employee's own papers
/// except those of a type HR marks "HR only". Used by the vault service and by the owner of the entry's files, so the file API follows the same answer.
/// </summary>
internal sealed class VaultAccess(HrmDbContext db, ICurrentActor actor, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, IOptionListReader typeReader)
{
    /// <summary>The field catalogue of the two classes a paper can have (the key stands for "papers of this class").</summary>
    internal static readonly FieldCatalog PaperFields = new("hrm.employee_documents",
    [
        new FieldInfo(PersonalKey, "PersonalPaper", VaultRules.Personal),
        new FieldInfo(RestrictedKey, "RestrictedPaper", VaultRules.Restricted),
    ]);

    internal const string PersonalKey = "personal_paper";
    internal const string RestrictedKey = "restricted_paper";

    internal DbContextScopeSource Source => new(db);

    /// <summary>The document types by code (inactive ones too: a paper keeps its type's meaning).</summary>
    public async Task<IReadOnlyDictionary<string, DocumentTypeInfo>> TypesAsync(CancellationToken cancellationToken)
    {
        var items = await typeReader.ItemsAsync(VaultEvents.TypeList, false, cancellationToken).ConfigureAwait(false);
        return items.ToDictionary(i => i.Code, i => VaultRules.TypeOf(i.Code, LabelOf(i.Label), i.Attributes, i.IsActive, Guid.Empty, 0), StringComparer.Ordinal);
    }

    internal static Dictionary<string, string> LabelOf(Names names)
    {
        var label = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(names.En))
        {
            label["en"] = names.En;
        }

        if (!string.IsNullOrEmpty(names.Ur))
        {
            label["ur"] = names.Ur;
        }

        return label;
    }

    internal static DocumentTypeInfo TypeOrDefault(IReadOnlyDictionary<string, DocumentTypeInfo> types, string code) =>
        types.TryGetValue(code, out var type) ? type : VaultRules.TypeOf(code, new Dictionary<string, string> { ["en"] = code }, default, false, Guid.Empty, 0);

    /// <summary>True when the caller holds the read permission and the data scope covers the entry (not yet the type's field class).</summary>
    public async Task<bool> InScopeAsync(EmployeeDocument row, string action, CancellationToken cancellationToken) =>
        await permissions.HasPermissionAsync(action == "read" ? VaultPermissions.Read : action == "create" ? VaultPermissions.Create : action == "delete" ? VaultPermissions.Remove : VaultPermissions.Update, cancellationToken).ConfigureAwait(false)
        && await scope.AllowsAsync(row, EmployeeDocumentAccess.Scope, action, Source, cancellationToken).ConfigureAwait(false);

    /// <summary>The entries (already in scope) the caller may see by the field class of their types and the "HR only" rule.</summary>
    public async Task<List<EmployeeDocument>> VisibleAsync(IReadOnlyList<EmployeeDocument> rows, IReadOnlyDictionary<string, DocumentTypeInfo> types, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return [];
        }

        var plan = await fields.PlanAsync(PaperFields, EmployeeDocumentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var maps = await plan.ResolveAsync(rows, Source, cancellationToken).ConfigureAwait(false);
        var own = await OwnEmploymentsAsync(rows, cancellationToken).ConfigureAwait(false);
        var result = new List<EmployeeDocument>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var type = TypeOrDefault(types, rows[i].DocumentType);
            var key = type.Restricted ? RestrictedKey : PersonalKey;
            if (maps[i].Of(key) >= FieldAccessLevel.ReadOnly && !(type.HrOnly && own.Contains(rows[i].EmploymentId) && !await VerifiesAsync(rows[i], cancellationToken).ConfigureAwait(false)))
            {
                result.Add(rows[i]);
            }
        }

        return result;
    }

    /// <summary>Whether the caller verifies papers of this person (HR): the right of a role for another company does not count (S1.84c, R-2600).</summary>
    public async Task<bool> VerifiesAsync(EmployeeDocument row, CancellationToken cancellationToken) =>
        await permissions.HasPermissionAsync(VaultPermissions.Verify, cancellationToken).ConfigureAwait(false)
        && await scope.AllowsActionAsync(row, EmployeeDocumentAccess.Scope, VaultPermissions.Verify, Source, cancellationToken).ConfigureAwait(false);

    public async Task<bool> VisibleAsync(EmployeeDocument row, IReadOnlyDictionary<string, DocumentTypeInfo> types, CancellationToken cancellationToken) =>
        (await VisibleAsync([row], types, cancellationToken).ConfigureAwait(false)).Count == 1;

    /// <summary>The employments among the entries that belong to the caller.</summary>
    private async Task<HashSet<Guid>> OwnEmploymentsAsync(IReadOnlyList<EmployeeDocument> rows, CancellationToken cancellationToken)
    {
        var ids = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var user = actor.UserId;
        return [.. await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id) && e.UserRef == user).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false)];
    }

    /// <summary>True when the entry's employment is the caller's own.</summary>
    public async Task<bool> IsOwnAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var user = actor.UserId;
        return await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == employmentId && e.UserRef == user, cancellationToken).ConfigureAwait(false);
    }
}
