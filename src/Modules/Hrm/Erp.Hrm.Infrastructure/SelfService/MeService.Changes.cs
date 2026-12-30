using Erp.Hrm.Contracts.SelfService;
using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.SelfService;

internal sealed partial class MeService
{
    public async Task<PeopleResult> ChangeRulesAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var (employment, failure) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var modes = await ModesAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var catalogue = PeopleCatalogue.Default;
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            kinds = ChangeKinds.All.Select(k => new { kind = k, mode = modes[k] }),
            contactKinds = PersonService.SelfContactKinds,
            addressKinds = PersonService.AddressKinds,
            relations = catalogue.Relations,
            maritalStatuses = catalogue.MaritalStatuses,
        });
    }

    public async Task<PeopleResult> ChangeRequestsAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var (employment, failure) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var rows = await db.Set<ChangeRequest>().AsNoTracking().Where(c => c.EmploymentId == employment.Id).OrderByDescending(c => c.CreatedAt).Take(100).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(r =>
            {
                var snapshot = r.CurrentSnapshot.RootElement;
                var returned = snapshot.TryGetProperty("returned", out var ret) && ret.ValueKind == JsonValueKind.Object ? ret : (JsonElement?)null;
                return new
                {
                    id = r.Id,
                    kind = r.EntityType,
                    entityId = r.EntityId,
                    status = r.Status,
                    proposed = r.Proposed.RootElement.Clone(),
                    summary = SelfServiceRules.Summary(r.EntityType, r.Proposed.RootElement),
                    createdAt = r.CreatedAt,
                    instanceId = r.WorkflowInstanceId,
                    returned = returned is not null,
                    canResend = returned is not null && r.Status == "submitted" && r.CreatedBy == actor.UserId,
                    returnReason = returned is { } x && x.TryGetProperty("reason", out var reason) ? reason.GetString() : null,
                    rowVersion = r.RowVersion,
                };
            }),
        });
    }

    public async Task<PeopleResult> RequestChangeAsync(ChangeRequestInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.ChangeCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (employment, failure) = await OwnAsync(input.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        return await CreateChangeAsync(employment, input.Kind, input.EntityId, input.Proposed, onBehalf: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ResubmitChangeAsync(Guid id, ChangeResubmitInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.ChangeCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // Only the person who asked (FR-XM-32: whoever else could write the values could then approve them); anybody else finds nothing.
        var row = await db.Set<ChangeRequest>().FirstOrDefaultAsync(c => c.Id == id && c.CreatedBy == actor.UserId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        var onBehalf = employment.UserRef != actor.UserId;
        if (onBehalf)
        {
            var (member, refused) = await TeamMemberAsync(employment.Id, SelfServicePermissions.TeamRequest, cancellationToken).ConfigureAwait(false);
            if (member is null)
            {
                return refused!;
            }
        }

        var snapshot = row.CurrentSnapshot.RootElement;
        if (row.Status != "submitted" || !(snapshot.TryGetProperty("returned", out var ret) && ret.ValueKind == JsonValueKind.Object))
        {
            return PeopleResult.Conflict(SelfServiceErrors.NotReturned);
        }

        if (input.RowVersion != row.RowVersion)
        {
            return PeopleResult.Conflict("errors.data.concurrency_conflict");
        }

        // What the company has closed since is closed for a second sending too, as for a new request (R-3757).
        var mode = row.EntityType == ChangeKinds.Photo
            ? await PhotoModeAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false)
            : (await ModesAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false))[row.EntityType];
        if (mode == ChangeModes.NotAllowed)
        {
            return PeopleResult.Forbidden(SelfServiceErrors.KindNotAllowed);
        }

        if (input.Proposed is not { ValueKind: JsonValueKind.Object } proposed)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["proposed"] = [ChangeApplier.ObjectRequired] });
        }

        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var changes = new ChangeApplier(db);
        var (errors, before) = await changes.CheckAsync(employment.PersonId, row.EntityType, row.EntityId, proposed, today, cancellationToken).ConfigureAwait(false);
        if (errors.Count == 0 && row.EntityType == ChangeKinds.Photo)
        {
            await CheckPhotoFileAsync(employment.PersonId, proposed, errors, cancellationToken).ConfigureAwait(false);
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        try
        {
            var now = clock.UtcNow;
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                row = await db.Set<ChangeRequest>().FirstOrDefaultAsync(c => c.Id == id && c.RowVersion == input.RowVersion, cancellationToken).ConfigureAwait(false)
                    ?? throw new DbUpdateConcurrencyException();
                row.Proposed = JsonDocument.Parse(proposed.GetRawText());
                row.CurrentSnapshot = Snapshot(before, null);
                EmploymentApplier.Bump(row, now, actor.UserId);
                // The engine first, then the row: a withdrawal takes its locks in that order, so the two cannot wait for each other (R-3757).
                await workflow.ResubmitAsync(SelfServiceNames.ChangeDocumentType, row.Id, WorkflowValues(employment, row.EntityType, proposed, onBehalf ? null : before), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict("errors.data.concurrency_conflict");
        }

        return new PeopleResult(PeopleOutcome.Pending, Body: new { id = row.Id, kind = row.EntityType, status = row.Status, instanceId = row.WorkflowInstanceId, rowVersion = row.RowVersion });
    }

    /// <summary>
    /// Makes one change request for an employment already resolved by the caller: the person's own (direct kinds apply at once) or, for a manager, a team member's
    /// (<paramref name="onBehalf"/>: it always waits for approval, the acting user is recorded in <c>created_by</c> and in the audit, and the manager is a subject of the
    /// approval so they never decide it, FR-XM-32, GHR-09).
    /// </summary>
    private async Task<PeopleResult> CreateChangeAsync(Employment employment, string? kind, Guid? entityId, JsonElement? proposedValues, bool onBehalf, CancellationToken cancellationToken)
    {
        if (kind is null || !ChangeKinds.Accepted.Contains(kind))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [kind is null ? ChangeApplier.Required : SelfServiceErrors.KindUnknown] });
        }

        if (kind == ChangeKinds.Photo && onBehalf)
        {
            return PeopleResult.Forbidden(SelfServiceErrors.KindNotAllowed); // a profile picture is the person's own to send
        }

        var mode = kind == ChangeKinds.Photo
            ? await PhotoModeAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false)
            : (await ModesAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false))[kind];
        if (onBehalf && mode == ChangeModes.Direct)
        {
            mode = ChangeModes.Approval; // somebody else's data never changes without a second person's decision
        }

        if (mode == ChangeModes.NotAllowed)
        {
            return PeopleResult.Forbidden(SelfServiceErrors.KindNotAllowed);
        }

        if (proposedValues is not { ValueKind: JsonValueKind.Object } proposed)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["proposed"] = [ChangeApplier.ObjectRequired] });
        }

        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var changes = new ChangeApplier(db);
        var (errors, before) = await changes.CheckAsync(employment.PersonId, kind, entityId, proposed, today, cancellationToken).ConfigureAwait(false);
        if (errors.Count == 0 && kind == ChangeKinds.Photo)
        {
            await CheckPhotoFileAsync(employment.PersonId, proposed, errors, cancellationToken).ConfigureAwait(false);
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var row = new ChangeRequest
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = employment.CompanyId,
            EmploymentId = employment.Id,
            EntityType = kind,
            EntityId = entityId,
            Proposed = JsonDocument.Parse(proposed.GetRawText()),
            CurrentSnapshot = Snapshot(before, null),
            FileIds = [],
            Status = mode == ChangeModes.Direct ? "applied" : "submitted",
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        try
        {
            string? refusal = null;
            Guid instance = Guid.Empty;
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                refusal = null;
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                if (mode == ChangeModes.Direct)
                {
                    refusal = await changes.ApplyAsync(employment.PersonId, kind, entityId, proposed, today, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                    if (refusal is not null)
                    {
                        return;
                    }
                }

                db.Add(row);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                if (mode == ChangeModes.Approval)
                {
                    var started = await workflow.StartAsync(new WorkflowStartRequest(SelfServiceNames.ChangeDocumentType, row.Id, employment.CompanyId, await SubjectsAsync(employment, onBehalf, cancellationToken).ConfigureAwait(false), WorkflowValues(employment, kind, proposed, onBehalf ? null : before)),
                        tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                    instance = started.InstanceId;
                    row.WorkflowInstanceId = instance;
                    row.RowVersion++;
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }

                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (refusal is not null)
            {
                db.ChangeTracker.Clear();
                return PeopleResult.Conflict(refusal);
            }

            var body = new { id = row.Id, kind = row.EntityType, status = row.Status, instanceId = mode == ChangeModes.Approval ? instance : (Guid?)null, rowVersion = row.RowVersion };
            return mode == ChangeModes.Direct ? new PeopleResult(PeopleOutcome.Created, Body: body) : new PeopleResult(PeopleOutcome.Pending, Body: body);
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Refused(pg);
        }
    }

    /// <summary>The mode of a profile photo change (slice S1.68c, R-1111): HR approves it while <c>hrm.ssp.photo_requires_approval</c> is on (the default), else it applies at once.</summary>
    private async Task<string> PhotoModeAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(SelfServiceNames.PhotoRequiresApprovalSetting, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.False ? ChangeModes.Direct : ChangeModes.Approval;
    }

    /// <summary>The file of a photo change must be a clean image the person uploaded to their own photo owner (<c>hrm.person_photos</c>) and not yet refused by the scan.</summary>
    private async Task CheckPhotoFileAsync(Guid personId, JsonElement proposed, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        var current = await services.GetRequiredService<IRecordFiles>().CurrentDetailsAsync(PersonPhotoNames.OwnerType, personId, null, ct).ConfigureAwait(false);
        var id = proposed.TryGetProperty("fileId", out var f) && f.ValueKind == JsonValueKind.String && Guid.TryParse(f.GetString(), out var parsed) ? parsed : (Guid?)null;
        var file = id is { } wanted ? current.FirstOrDefault(c => c.Id == wanted) : null;
        if (file is null)
        {
            errors["fileId"] = [SelfServiceErrors.PhotoFileMissing];
        }
        else if (file.Status is FileStatuses.Infected or FileStatuses.Quarantined)
        {
            errors["fileId"] = [SelfServiceErrors.PhotoFileRefused];
        }
        else if (!PersonPhotoNames.ImageTypes.Contains(file.ContentType, StringComparer.OrdinalIgnoreCase))
        {
            errors["fileId"] = [SelfServiceErrors.PhotoNotImage];
        }
    }

    private async Task<List<Guid>> SubjectsAsync(Employment employment, bool onBehalf, CancellationToken ct)
    {
        var list = await OwnEmployment.UsersAsync(db, employment, ct).ConfigureAwait(false);
        if (onBehalf && !list.Contains(actor.UserId))
        {
            list.Add(actor.UserId);
        }

        return list;
    }

    internal static JsonDocument Snapshot(object? before, object? returned) =>
        JsonSerializer.SerializeToDocument(new { values = before, returned }, JsonSerializerOptions.Web);

    /// <summary>
    /// The values of the approval request. <paramref name="before"/> is the person's current value; a request made on behalf leaves it out (R-534 review M1): the
    /// manager is the requester and reads the request's values, while the record shows them only masked (the address) or not at all. The approver reads the current
    /// value from the record itself.
    /// </summary>
    private static Dictionary<string, JsonElement> WorkflowValues(Employment employment, string kind, JsonElement proposed, object? before)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["company"] = JsonSerializer.SerializeToElement(employment.CompanyId.ToString()),
            ["kind"] = JsonSerializer.SerializeToElement(kind),
            ["summary"] = JsonSerializer.SerializeToElement(SelfServiceRules.Summary(kind, proposed)),
            ["current"] = JsonSerializer.SerializeToElement(before is null ? string.Empty : SelfServiceRules.Summary(kind, JsonSerializer.SerializeToElement(before, JsonSerializerOptions.Web))),
            ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
            ["employment"] = JsonSerializer.SerializeToElement(employment.Id.ToString()), // the manager step follows the subject's employment (R-305)
        };
        if (employment.UserRef is { } user)
        {
            values["employee"] = JsonSerializer.SerializeToElement(user.ToString());
        }

        return values;
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
