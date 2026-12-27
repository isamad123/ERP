using System.Globalization;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Assets;

internal sealed partial class AssetService
{
    private Task<bool> SeesValueAsync(Guid company, CancellationToken ct) => MayInAsync(company, ct, AssetPermissions.ReadValue);

    private static object View(Asset a, bool value, string? serial, string? typeCode) => new
    {
        a.Id, a.CompanyId, a.AssetTypeId, typeCode, a.Tag, a.Description, a.Condition, a.Status, a.AcquiredOn, a.RowVersion,
        serial = value ? serial : null, recoveryValue = value ? a.RecoveryValue?.ToString("0.0000", CultureInfo.InvariantCulture) : null,
    };

    private async Task<string?> OpenSerialAsync(Asset a, CancellationToken ct) =>
        a.Serial is null ? null : CaseSeal.Open(await keys.GetAsync(ct).ConfigureAwait(false), a.Serial, AssetNames.SerialPurpose);

    public async Task<PeopleResult> AssetsAsync(Guid? companyId, string? status, Guid? typeId, string? search, string? waiting, int? limit, int? offset, CancellationToken cancellationToken)
    {
        if (!await StaffAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await CompanyAsync(companyId, cancellationToken, Staff).ConfigureAwait(false) is not { } company)
        {
            return Done(new { total = 0, assets = Array.Empty<object>() });
        }

        var q = db.Set<Asset>().AsNoTracking().Where(a => a.CompanyId == company);
        if (!string.IsNullOrEmpty(status))
        {
            q = q.Where(a => a.Status == status);
        }

        if (typeId is { } t)
        {
            q = q.Where(a => a.AssetTypeId == t);
        }

        if (search?.Trim() is { Length: > 0 } term)
        {
            q = q.Where(a => a.Tag == term || (a.Description != null && EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(a.Description), global::Erp.BuildingBlocks.Infrastructure.Persistence.ListSearch.Pattern(term))));
        }

        if (waiting?.Trim() is { Length: > 0 } matter)
        {
            q = WaitingFor(q, matter, await TodayAsync(company, cancellationToken).ConfigureAwait(false)); // S1.89b
        }

        var total = await q.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await q.OrderBy(a => a.Tag).Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 50, 1, 200)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var codes = await db.Set<AssetType>().AsNoTracking().Where(x => x.CompanyId == company).ToDictionaryAsync(x => x.Id, x => x.Code, cancellationToken).ConfigureAwait(false);
        var value = await SeesValueAsync(company, cancellationToken).ConfigureAwait(false);
        var shown = new List<object>();
        foreach (var a in rows)
        {
            shown.Add(View(a, value, value ? await OpenSerialAsync(a, cancellationToken).ConfigureAwait(false) : null, codes.GetValueOrDefault(a.AssetTypeId)));
        }

        if (value && rows.Count > 0)
        {
            await accessLog.RecordAsync("hrm.assets", null, ["serial", "recovery_value"], "view", rows.Count, cancellationToken).ConfigureAwait(false);
        }

        return Done(new { total, assets = shown, holders = await HoldersAsync(rows, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> AssetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await StaffAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var a = await db.Set<Asset>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken).ConfigureAwait(false);
        if (a is null || !await MayInAsync(a.CompanyId, cancellationToken, Staff).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var value = await SeesValueAsync(a.CompanyId, cancellationToken).ConfigureAwait(false);
        var issues = await db.Set<AssetIssue>().AsNoTracking().Where(i => i.AssetId == id).OrderByDescending(i => i.IssuedOn).ThenByDescending(i => i.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = issues.Select(i => i.Id).ToList();
        var returns = await db.Set<AssetReturn>().AsNoTracking().Where(r => ids.Contains(r.AssetIssueId)).ToDictionaryAsync(r => r.AssetIssueId, cancellationToken).ConfigureAwait(false);
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => issues.Select(i => i.EmploymentId).Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, cancellationToken).ConfigureAwait(false);
        var typeCode = await db.Set<AssetType>().AsNoTracking().Where(t => t.Id == a.AssetTypeId).Select(t => t.Code).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (value)
        {
            await accessLog.RecordAsync("hrm.assets", id, ["serial", "recovery_value"], "view", 1, cancellationToken).ConfigureAwait(false);
        }

        return Done(new
        {
            asset = View(a, value, value ? await OpenSerialAsync(a, cancellationToken).ConfigureAwait(false) : null, typeCode),
            history = issues.Select(i => new
            {
                i.Id, i.EmploymentId, employeeNo = numbers.GetValueOrDefault(i.EmploymentId), i.IssuedOn, i.ExpectedReturnOn, i.ConditionOut, i.AcknowledgedAt, i.Status, i.ReturnRequestedAt, i.ReturnRequestNote,
                returnedOn = returns.GetValueOrDefault(i.Id)?.ReturnedOn, conditionIn = returns.GetValueOrDefault(i.Id)?.ConditionIn,
                returnNote = returns.GetValueOrDefault(i.Id)?.Note, // S1.89b: what was written at the return
            }),
        });
    }

    private async Task<(Asset? Row, PeopleResult? Refusal)> BuildAsync(AssetWrite write, Asset? existing, Guid company, CancellationToken ct)
    {
        var condition = write.Condition ?? existing?.Condition ?? "new";
        if (!Conditions.Contains(condition))
        {
            return (null, PeopleResult.Invalid(ConditionInvalid));
        }

        if (write.RecoveryValue is { } v && (v < 0 || v > 999_999_999_999m || decimal.Round(v, 4) != v))
        {
            return (null, PeopleResult.Invalid(ValueInvalid));
        }

        if (write.Description is not null && Text(write.Description, 500) is null && write.Description.Length > 0)
        {
            return (null, PeopleResult.Invalid(NameInvalid));
        }

        var now = Now();
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        Asset row;
        if (existing is null)
        {
            var tag = Text(write.Tag, 60);
            if (tag is null)
            {
                return (null, PeopleResult.Invalid(TagInvalid));
            }

            var type = write.AssetTypeId is { } tid ? await db.Set<AssetType>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid && t.CompanyId == company && t.Status == "active" && t.Kind != "resource", ct).ConfigureAwait(false) : null;
            if (type is null)
            {
                return (null, PeopleResult.Invalid(TypeInvalid));
            }

            row = new Asset { Id = Guid.CreateVersion7(now), CompanyId = company, AssetTypeId = type.Id, Tag = tag, Status = "in_stock", RowVersion = 1, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId };
        }
        else
        {
            row = existing;
        }

        row.Condition = condition;
        row.Description = write.Description is null ? row.Description : Text(write.Description, 500);
        row.AcquiredOn = write.AcquiredOn ?? row.AcquiredOn;
        if (write.RecoveryValue is { } rv)
        {
            row.RecoveryValue = rv;
        }

        if (write.Serial is not null)
        {
            row.Serial = Text(write.Serial, 120) is { } serial ? CaseSeal.Seal(enc, serial, AssetNames.SerialPurpose) : null;
        }

        return (row, null);
    }

    public async Task<PeopleResult> CreateAssetAsync(AssetWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await CompanyAsync(write.CompanyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false) is not { } company)
        {
            return PeopleResult.NotFound;
        }

        var (row, refusal) = await BuildAsync(write, null, company, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return refusal!;
        }

        if (await db.Set<Asset>().AnyAsync(a => a.CompanyId == company && a.Tag == row.Tag, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(TagTaken);
        }

        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { row.Id, row.Tag, row.Status });
    }

    public async Task<PeopleResult> UpdateAssetAsync(Guid id, AssetWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Asset>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await MayInAsync(row.CompanyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status == "retired")
        {
            return PeopleResult.Conflict(Retired);
        }

        if (write.RecoveryValue is not null || write.Serial is not null)
        {
            if (!await SeesValueAsync(row.CompanyId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(); // changing the value or the serial takes the right to read them
            }
        }

        var (changed, refusal) = await BuildAsync(write, row, row.CompanyId, cancellationToken).ConfigureAwait(false);
        if (changed is null)
        {
            return refusal!;
        }

        EmploymentApplier.Bump(row, Now(), actor.UserId);
        if (!await SavedAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(ChangedMeanwhile);
        }

        return Done(new { row.Id, row.Tag, row.Status, row.RowVersion });
    }

    public async Task<PeopleResult> RetireAssetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Asset>().FirstOrDefaultAsync(a => a.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await MayInAsync(row.CompanyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (row.Status == "issued")
        {
            return PeopleResult.Conflict(InUse); // an asset still with someone is returned or marked lost first
        }

        if (row.Status != "retired")
        {
            row.Status = "retired";
            EmploymentApplier.Bump(row, Now(), actor.UserId);
            if (!await SavedAsync(cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(ChangedMeanwhile);
            }
        }

        return Done(new { row.Id, row.Status });
    }

    public async Task<PeopleResult> ImportAsync(Guid? companyId, IReadOnlyList<AssetWrite>? rows, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (rows is not { Count: > 0 and <= MaxImport })
        {
            return PeopleResult.Invalid(ImportInvalid);
        }

        if (await CompanyAsync(companyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false) is not { } company)
        {
            return PeopleResult.NotFound;
        }

        if (!await SeesValueAsync(company, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>();
        var built = new List<Asset>();
        var tags = new HashSet<string>(StringComparer.Ordinal);
        var existing = (await db.Set<Asset>().AsNoTracking().Where(a => a.CompanyId == company).Select(a => a.Tag).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var (row, refusal) = await BuildAsync(rows[i], null, company, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                errors["row " + (i + 1).ToString(CultureInfo.InvariantCulture)] = [refusal!.Error!];
            }
            else if (existing.Contains(row.Tag) || !tags.Add(row.Tag))
            {
                errors["row " + (i + 1).ToString(CultureInfo.InvariantCulture)] = [TagTaken];
            }
            else
            {
                built.Add(row);
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors); // all or nothing: nothing is written while any row is refused
        }

        db.AddRange(built);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { imported = built.Count });
    }

    public async Task<PeopleResult> ExportAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var all = await AssetsAsync(companyId, null, null, null, null, 200, 0, cancellationToken).ConfigureAwait(false);
        return all;
    }
}
