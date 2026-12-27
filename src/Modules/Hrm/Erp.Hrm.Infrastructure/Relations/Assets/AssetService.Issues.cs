using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Assets;

internal sealed partial class AssetService
{
    private static object IssueView(AssetIssue i, string? tag, AssetType? type, AssetReturn? r) => new
    {
        i.Id, i.AssetId, tag, typeCode = type?.Code, typeName = type?.NameI18n.RootElement, i.EmploymentId, i.IssuedOn, i.ExpectedReturnOn, i.ConditionOut, i.AcknowledgedAt, i.Status, returnedOn = r?.ReturnedOn, conditionIn = r?.ConditionIn, i.RowVersion,
        i.ReturnRequestedAt, i.ReturnRequestNote, // S1.71c (AST-06): the employee asked to give it back
    };

    /// <summary>The neutral notice of an issue: the link and the company, never the asset or its tag.</summary>
    private void NotifyIssued(AssetIssue issue, Guid user, DateTimeOffset now) => db.Add(new OutboxMessage
    {
        Id = Guid.CreateVersion7(now),
        OccurredAt = now,
        EventType = AssetNames.IssuedEvent,
        AggregateType = AssetNames.AggregateType,
        AggregateId = issue.Id,
        Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?> { ["id"] = issue.Id, ["company_id"] = issue.CompanyId, ["link"] = "/me/assets", ["user_id"] = user }, JsonSerializerOptions.Web),
        Headers = JsonSerializer.SerializeToDocument(new { actor = actor.UserId }, JsonSerializerOptions.Web),
    });

    public async Task<PeopleResult> IssueAsync(Guid assetId, AssetIssueWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(AssetPermissions.Issue, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var asset = await db.Set<Asset>().FirstOrDefaultAsync(a => a.Id == assetId, cancellationToken).ConfigureAwait(false);
        if (asset is null || !await MayInAsync(asset.CompanyId, cancellationToken, AssetPermissions.Issue).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (asset.Status != "in_stock")
        {
            return PeopleResult.Conflict(NotInStock);
        }

        var employment = write.EmploymentId is { } eid ? await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == eid && e.CompanyId == asset.CompanyId && Current.Contains(e.Status), cancellationToken).ConfigureAwait(false) : null;
        if (employment is null)
        {
            return PeopleResult.Invalid(EmploymentInvalid);
        }

        var condition = write.Condition ?? asset.Condition;
        if (!Conditions.Contains(condition))
        {
            return PeopleResult.Invalid(ConditionInvalid);
        }

        var today = await TodayAsync(asset.CompanyId, cancellationToken).ConfigureAwait(false);
        if (write.ExpectedReturnOn is { } due && due < today)
        {
            return PeopleResult.Invalid(DateInvalid);
        }

        var now = Now();
        var issue = new AssetIssue
        {
            Id = Guid.CreateVersion7(now), CompanyId = asset.CompanyId, AssetId = asset.Id, EmploymentId = employment.Id, IssuedOn = today, ExpectedReturnOn = write.ExpectedReturnOn, ConditionOut = condition,
            Status = "issued", IssuedBy = actor.UserId, RowVersion = 1, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId,
        };
        asset.Status = "issued";
        EmploymentApplier.Bump(asset, now, actor.UserId);
        db.Add(issue);
        var needsAck = await db.Set<AssetType>().AsNoTracking().Where(t => t.Id == asset.AssetTypeId).Select(t => t.RequiresAck).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (needsAck && employment.UserRef is { } user)
        {
            NotifyIssued(issue, user, now);
        }

        if (!await SavedAsync(cancellationToken).ConfigureAwait(false))
        {
            // Two people gave the asset out at once, or it was changed meanwhile (S1.93, R-2850): the one who came second is told which.
            var status = await db.Set<Asset>().AsNoTracking().Where(a => a.Id == assetId).Select(a => a.Status).FirstAsync(cancellationToken).ConfigureAwait(false);
            return PeopleResult.Conflict(status == "in_stock" ? ChangedMeanwhile : NotInStock);
        }

        return Created(new { issue.Id, issue.AssetId, issue.Status, needsAck });
    }

    public async Task<PeopleResult> ReturnAsync(Guid issueId, AssetReturnWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(AssetPermissions.Issue, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var issue = await db.Set<AssetIssue>().FirstOrDefaultAsync(i => i.Id == issueId, cancellationToken).ConfigureAwait(false);
        if (issue is null || !await MayInAsync(issue.CompanyId, cancellationToken, AssetPermissions.Issue).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (issue.Status != "issued")
        {
            return PeopleResult.Conflict(NotIssued);
        }

        if (write.Condition is null || !Conditions.Contains(write.Condition))
        {
            return PeopleResult.Invalid(ConditionInvalid);
        }

        var asset = await db.Set<Asset>().FirstAsync(a => a.Id == issue.AssetId, cancellationToken).ConfigureAwait(false);
        var now = Now();
        db.Add(new AssetReturn
        {
            Id = Guid.CreateVersion7(now), CompanyId = issue.CompanyId, AssetIssueId = issue.Id, ReturnedOn = await TodayAsync(issue.CompanyId, cancellationToken).ConfigureAwait(false),
            ConditionIn = write.Condition, ReceivedBy = actor.UserId, Note = Text(write.Note, 500), CreatedAt = now, CreatedBy = actor.UserId,
        });
        issue.Status = "returned";
        EmploymentApplier.Bump(issue, now, actor.UserId);
        asset.Status = "in_stock";
        asset.Condition = write.Condition;
        EmploymentApplier.Bump(asset, now, actor.UserId);
        if (!await SavedAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(ChangedMeanwhile);
        }

        return Done(new { issue.Id, issue.Status });
    }

    public async Task<PeopleResult> MarkLostAsync(Guid issueId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Issue, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var issue = await db.Set<AssetIssue>().FirstOrDefaultAsync(i => i.Id == issueId, cancellationToken).ConfigureAwait(false);
        if (issue is null || !await MayInAsync(issue.CompanyId, cancellationToken, AssetPermissions.Issue).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (issue.Status != "issued")
        {
            return PeopleResult.Conflict(NotIssued);
        }

        var asset = await db.Set<Asset>().FirstAsync(a => a.Id == issue.AssetId, cancellationToken).ConfigureAwait(false);
        var now = Now();
        issue.Status = "lost";
        EmploymentApplier.Bump(issue, now, actor.UserId);
        asset.Status = "lost";
        EmploymentApplier.Bump(asset, now, actor.UserId);
        if (!await SavedAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(ChangedMeanwhile);
        }

        return Done(new { issue.Id, issue.Status });
    }

    public async Task<PeopleResult> AcknowledgeAsync(Guid issueId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.ReadOwn, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var issue = own is null ? null : await db.Set<AssetIssue>().FirstOrDefaultAsync(i => i.Id == issueId && i.EmploymentId == own.Id, cancellationToken).ConfigureAwait(false);
        if (issue is null)
        {
            return PeopleResult.NotFound; // somebody else's asset answers like one that does not exist
        }

        if (issue.AcknowledgedAt is not null)
        {
            return PeopleResult.Conflict(AlreadyAcknowledged);
        }

        if (issue.Status != "issued")
        {
            return PeopleResult.Conflict(NotIssued);
        }

        issue.AcknowledgedAt = Now();
        EmploymentApplier.Bump(issue, Now(), actor.UserId);
        if (!await SavedAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(ChangedMeanwhile);
        }

        return Done(new { issue.Id, issue.AcknowledgedAt });
    }

    /// <summary>
    /// The employee asks to give an asset back (slice S1.71c, FR-HRM-AST-06, R-1745): their own issued asset, once. It records the wish and tells the person who issued it; the asset stays with
    /// the employee until HR takes it back (<see cref="ReturnAsync"/>).
    /// </summary>
    public async Task<PeopleResult> RequestReturnAsync(Guid issueId, AssetReturnAsk ask, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ask);
        if (!await MayAsync(AssetPermissions.ReadOwn, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var issue = own is null ? null : await db.Set<AssetIssue>().FirstOrDefaultAsync(i => i.Id == issueId && i.EmploymentId == own.Id, cancellationToken).ConfigureAwait(false);
        if (issue is null)
        {
            return PeopleResult.NotFound; // somebody else's asset answers like one that does not exist
        }

        if (issue.Status != "issued")
        {
            return PeopleResult.Conflict(NotIssued);
        }

        if (issue.ReturnRequestedAt is not null)
        {
            return PeopleResult.Conflict(ReturnAlreadyAsked);
        }

        var note = ask.Note?.Trim();
        if (note is { Length: > 500 })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [NoteTooLong] });
        }

        var now = Now();
        issue.ReturnRequestedAt = now;
        issue.ReturnRequestNote = string.IsNullOrEmpty(note) ? null : note;
        EmploymentApplier.Bump(issue, now, actor.UserId);
        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = AssetNames.ReturnRequestedEvent,
            AggregateType = AssetNames.AggregateType,
            AggregateId = issue.Id,
            Payload = JsonSerializer.SerializeToDocument(new Dictionary<string, object?> { ["id"] = issue.Id, ["company_id"] = issue.CompanyId, ["link"] = "/people/employees/" + issue.EmploymentId.ToString("D"), ["user_id"] = issue.IssuedBy, ["asked_by"] = actor.UserId }, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor = actor.UserId }, JsonSerializerOptions.Web),
        });
        if (!await SavedAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(ChangedMeanwhile); // asked twice at once, or HR took it back meanwhile
        }

        return Done(new { issue.Id, issue.ReturnRequestedAt });
    }

    private async Task<List<object>> IssuesOfAsync(Guid employmentId, bool onlyOut, CancellationToken ct)
    {
        var q = db.Set<AssetIssue>().AsNoTracking().Where(i => i.EmploymentId == employmentId);
        if (onlyOut)
        {
            q = q.Where(i => i.Status == "issued");
        }

        var issues = await q.OrderByDescending(i => i.IssuedOn).ThenByDescending(i => i.Id).Take(200).ToListAsync(ct).ConfigureAwait(false);
        var assetIds = issues.Select(i => i.AssetId).ToList();
        var assets = await db.Set<Asset>().AsNoTracking().Where(a => assetIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, ct).ConfigureAwait(false);
        var typeIds = assets.Values.Select(a => a.AssetTypeId).Distinct().ToList();
        var types = await db.Set<AssetType>().AsNoTracking().Where(t => typeIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct).ConfigureAwait(false);
        var ids = issues.Select(i => i.Id).ToList();
        var returns = await db.Set<AssetReturn>().AsNoTracking().Where(r => ids.Contains(r.AssetIssueId)).ToDictionaryAsync(r => r.AssetIssueId, ct).ConfigureAwait(false);
        return [.. issues.Select(i => IssueView(i, assets.GetValueOrDefault(i.AssetId)?.Tag, assets.TryGetValue(i.AssetId, out var a) ? types.GetValueOrDefault(a.AssetTypeId) : null, returns.GetValueOrDefault(i.Id)))];
    }

    public async Task<PeopleResult> MyAssetsAsync(CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.ReadOwn, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        return Done(own is null ? [] : await IssuesOfAsync(own.Id, false, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PeopleResult> EmploymentAssetsAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await MayInAsync(employment.CompanyId, cancellationToken, Staff).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        return Done(await IssuesOfAsync(employmentId, false, cancellationToken).ConfigureAwait(false));
    }
}
