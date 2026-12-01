using Erp.Hrm.Contracts.SelfService;
using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore.Storage;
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
            contactKinds = PersonService.ContactKinds,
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

        if (input.Kind is null || !ChangeKinds.All.Contains(input.Kind))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [input.Kind is null ? ChangeApplier.Required : SelfServiceErrors.KindUnknown] });
        }

        var mode = (await ModesAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false))[input.Kind];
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
        var (errors, before) = await changes.CheckAsync(employment.PersonId, input.Kind, input.EntityId, proposed, today, cancellationToken).ConfigureAwait(false);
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
            EntityType = input.Kind,
            EntityId = input.EntityId,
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
                    refusal = await changes.ApplyAsync(employment.PersonId, input.Kind, input.EntityId, proposed, today, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                    if (refusal is not null)
                    {
                        return;
                    }
                }

                db.Add(row);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                if (mode == ChangeModes.Approval)
                {
                    var started = await workflow.StartAsync(new WorkflowStartRequest(SelfServiceNames.ChangeDocumentType, row.Id, employment.CompanyId, employment.UserRef is { } subject ? [subject] : [], WorkflowValues(employment, input.Kind, proposed, before)),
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

    internal static JsonDocument Snapshot(object? before, object? returned) =>
        JsonSerializer.SerializeToDocument(new { values = before, returned }, JsonSerializerOptions.Web);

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
