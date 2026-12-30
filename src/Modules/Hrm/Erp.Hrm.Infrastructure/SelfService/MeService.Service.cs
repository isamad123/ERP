using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Contracts.SelfService;
using System.Text.Json;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.SelfService;

internal sealed partial class MeService
{
    private const int NoteLength = 1000;

    /// <summary>A letter request from a phone's queued command: a letter is made with a connection.</summary>
    public const string LetterNeedsConnection = "errors.sync.online_only";

    public async Task<PeopleResult> ServiceKindsAsync(CancellationToken cancellationToken)
    {
        var items = await options.ItemsAsync(SelfServiceNames.ServiceKindsList, activeOnly: true, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = items.OrderBy(i => i.Seq).Select(i => new { code = i.Code, label = new { en = i.Label.En, ur = i.Label.Ur }, isLetter = LetterTypeOf(i.Attributes) is not null }),
        });
    }

    private static string? LetterTypeOf(JsonElement attributes) =>
        attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty("letterType", out var t) && t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()) ? t.GetString() : null;

    public async Task<PeopleResult> ServiceRequestsAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var (employment, failure) = await OwnAsync(employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var rows = await db.Set<ServiceRequest>().AsNoTracking().Where(s => s.EmploymentId == employment.Id).OrderByDescending(s => s.CreatedAt).Take(100).ToListAsync(cancellationToken).ConfigureAwait(false);
        var letterStatus = await LetterStatusesAsync(rows, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(r =>
            {
                var letterId = LetterIdOf(r);
                var status = EffectiveStatus(r, letterId is { } id && letterStatus.TryGetValue(id, out var ls) ? ls : null);
                return new
                {
                    id = r.Id,
                    requestNo = r.RequestNo,
                    kind = r.Kind,
                    status,
                    note = r.Details.RootElement.TryGetProperty("note", out var n) ? n.GetString() : null,
                    reason = r.Details.RootElement.TryGetProperty("reason", out var why) ? why.GetString() : null,
                    letterId,
                    createdAt = r.CreatedAt,
                    canCancel = status is "submitted" or "in_progress" && (letterId is null || (letterId is { } l && letterStatus.TryGetValue(l, out var s2) && s2 == "draft")),
                    rowVersion = r.RowVersion,
                };
            }),
        });
    }

    private static Guid? LetterIdOf(ServiceRequest row) =>
        row.Details.RootElement.TryGetProperty("letterId", out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var id) ? id : null;

    private async Task<Dictionary<Guid, string>> LetterStatusesAsync(IEnumerable<ServiceRequest> rows, CancellationToken ct)
    {
        var ids = rows.Select(LetterIdOf).Where(i => i is not null).Select(i => i!.Value).Distinct().ToList();
        return ids.Count == 0 ? [] : await db.Set<EmployeeLetter>().AsNoTracking().Where(l => ids.Contains(l.Id)).ToDictionaryAsync(l => l.Id, l => l.Status, ct).ConfigureAwait(false);
    }

    /// <summary>The status a person sees: for a letter request it follows the letter (issued is fulfilled, cancelled is cancelled, anything else is in progress); otherwise the stored one.</summary>
    private static string EffectiveStatus(ServiceRequest row, string? letter)
    {
        if (row.Status == "cancelled" || letter is null)
        {
            return row.Status;
        }

        return letter switch
        {
            "issued" or "acknowledged" => "fulfilled",
            "cancelled" => "cancelled",
            _ => "in_progress",
        };
    }

    public async Task<PeopleResult> RequestServiceAsync(ServiceRequestInput input, CancellationToken cancellationToken)
    {
        var result = await MakeServiceRequestAsync(input, cancellationToken).ConfigureAwait(false);
        // S1.71a (R-1661): a phone keeps only the title and the receipt of a refusal, so a field refusal of the queued command is titled with its first field key.
        return currentAction.IsPresent && result.FieldErrors is { Count: > 0 } fields && fields.First().Value is [var first, ..] ? result with { Error = first } : result;
    }

    private async Task<PeopleResult> MakeServiceRequestAsync(ServiceRequestInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.ServiceCreate, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var (employment, failure) = await OwnAsync(input.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var item = (await options.ItemsAsync(SelfServiceNames.ServiceKindsList, activeOnly: true, cancellationToken).ConfigureAwait(false)).FirstOrDefault(i => i.Code == input.Kind);
        if (item is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [input.Kind is null ? ChangeApplier.Required : SelfServiceErrors.ServiceKindUnknown] });
        }

        var note = input.Note?.Trim();
        if (note is { Length: > NoteLength })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [ChangeApplier.TooLong] });
        }

        Guid? letterId = null;
        string? letterType = LetterTypeOf(item.Attributes);
        if (letterType is not null && currentAction.IsPresent)
        {
            return PeopleResult.Invalid(LetterNeedsConnection); // S1.71a: the letter is made in other transactions, so it cannot be part of a queued command
        }

        if (letterType is not null)
        {
            // The S1.24 letter request does the rest: a self-service type is made at once, any other waits for HR.
            var made = await letters.RequestAsync(letterType, input.Language, cancellationToken).ConfigureAwait(false);
            if (made.Outcome is not (PeopleOutcome.Created or PeopleOutcome.Done))
            {
                return made;
            }

            var element = JsonSerializer.SerializeToElement(made.Body, JsonSerializerOptions.Web);
            letterId = element.TryGetProperty("id", out var idElement) && idElement.TryGetGuid(out var lid) ? lid : null;
        }

        var now = clock.UtcNow;
        var today = await TodayAsync(employment.CompanyId, cancellationToken).ConfigureAwait(false);
        var number = new NumberRequest(SelfServiceNames.NumberType, employment.CompanyId, null, today);
        var row = new ServiceRequest
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = employment.CompanyId,
            EmploymentId = employment.Id,
            Kind = item.Code,
            Details = JsonSerializer.SerializeToDocument(new { note, language = input.Language, letterId, letterType }, JsonSerializerOptions.Web),
            Status = letterId is null ? "submitted" : "in_progress",
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        object Made() => new { id = row.Id, requestNo = row.RequestNo, kind = row.Kind, status = row.Status, letterId, rowVersion = row.RowVersion };
        try
        {
            if (!currentAction.IsPresent)
            {
                row.RequestNo = await numbers.AssignOnCreateAsync(number, cancellationToken).ConfigureAwait(false);
                db.Add(row);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new PeopleResult(PeopleOutcome.Created, Body: Made());
            }

            // S1.71a (R-1661): a phone's command records its receipt with the request (never caught: a parallel copy's ClientActionSupersededException rolls this back).
            ClientActionReceipt? receipt = null;
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false);
                row.RequestNo = await numbers.AssignAsync(number, tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                db.Add(row);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                receipt = await actions.RecordAsync(tx.GetDbTransaction(), new ClientActionResult(ClientActionOutcome.Accepted, 201, row.Id.ToString("D")), cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
            var body = JsonSerializer.SerializeToNode(receipt, JsonSerializerOptions.Web)!.AsObject();
            body["request"] = JsonSerializer.SerializeToNode(Made(), JsonSerializerOptions.Web);
            return new PeopleResult(PeopleOutcome.Created, Body: body);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Refused(pg);
        }
    }

    public async Task<PeopleResult> CancelServiceAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.ServiceCancel, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == actor.UserId).Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.Set<ServiceRequest>().FirstOrDefaultAsync(s => s.Id == id && own.Contains(s.EmploymentId), cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        var letterId = LetterIdOf(row);
        EmployeeLetter? letter = letterId is { } lid ? await db.Set<EmployeeLetter>().FirstOrDefaultAsync(l => l.Id == lid, cancellationToken).ConfigureAwait(false) : null;
        if (row.Status is not ("submitted" or "in_progress") || (letter is not null && letter.Status != "draft"))
        {
            return PeopleResult.Conflict(SelfServiceErrors.NotPending);
        }

        var now = clock.UtcNow;
        row.Status = "cancelled";
        EmploymentApplier.Bump(row, now, actor.UserId);
        if (letter is not null)
        {
            // Nothing was numbered or issued yet: the draft goes with the request.
            letter.Status = "cancelled";
            letter.CancelledAt = now;
            letter.CancelReason = "Cancelled by the employee";
            EmploymentApplier.Bump(letter, now, actor.UserId);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(SelfServiceErrors.NotPending);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
    }

    // ================================================================== HR's queue of requests that are not letters

    public async Task<PeopleResult> ServiceQueueAsync(string? status, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.ServiceHandle, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = await scope.ApplyActionAsync(db.Set<ServiceRequest>().AsNoTracking(), ServiceRequestAccess.Scope, SelfServicePermissions.ServiceHandle, Source, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(status))
        {
            query = query.Where(s => s.Status == status);
        }
        else
        {
            query = query.Where(s => s.Status == "submitted" || s.Status == "in_progress");
        }

        var rows = await query.OrderBy(s => s.CreatedAt).Take(200)
            .Join(db.Set<Employment>().AsNoTracking(), s => s.EmploymentId, e => e.Id, (s, e) => new { Row = s, e.EmployeeNo })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Where(x => LetterIdOf(x.Row) is null).Select(x => new
            {
                id = x.Row.Id,
                requestNo = x.Row.RequestNo,
                kind = x.Row.Kind,
                status = x.Row.Status,
                employmentId = x.Row.EmploymentId,
                employeeNo = x.EmployeeNo,
                note = x.Row.Details.RootElement.TryGetProperty("note", out var n) ? n.GetString() : null,
                createdAt = x.Row.CreatedAt,
                rowVersion = x.Row.RowVersion,
            }),
        });
    }

    public async Task<PeopleResult> HandleServiceAsync(Guid id, ServiceStatusInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!await permissions.HasPermissionAsync(SelfServicePermissions.ServiceHandle, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = await scope.ApplyActionAsync(db.Set<ServiceRequest>(), ServiceRequestAccess.Scope, SelfServicePermissions.ServiceHandle, Source, cancellationToken).ConfigureAwait(false);
        var row = await query.FirstOrDefaultAsync(s => s.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || LetterIdOf(row) is not null)
        {
            return PeopleResult.NotFound;
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (await Employments.OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(SelfServiceErrors.OwnRequest); // nobody handles their own request (FR-XM-32)
        }

        if (input.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid("errors.hrm.row_version_required");
        }

        if (row.RowVersion != expected)
        {
            return PeopleResult.Conflict("errors.hrm.concurrency");
        }

        var allowed = (row.Status, input.Status) switch
        {
            ("submitted", "in_progress") => true,
            ("submitted" or "in_progress", "fulfilled" or "rejected") => true,
            _ => false,
        };
        if (!allowed)
        {
            return PeopleResult.Conflict(SelfServiceErrors.ServiceStatusInvalid);
        }

        var reason = input.Reason?.Trim();
        if (input.Status == "rejected" && string.IsNullOrEmpty(reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [SelfServiceErrors.ReasonRequired] });
        }

        var now = clock.UtcNow;
        // The notice names the kind in the customer's words (part G12, B62); an entry that was switched off since keeps its name.
        var kindName = (await options.ItemsAsync(SelfServiceNames.ServiceKindsList, activeOnly: false, cancellationToken).ConfigureAwait(false)).FirstOrDefault(i => i.Code == row.Kind)?.Label;
        row.Status = input.Status!;
        if (reason is not null)
        {
            var details = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.Details.RootElement.GetRawText()) ?? [];
            details["reason"] = JsonSerializer.SerializeToElement(reason);
            row.Details = JsonSerializer.SerializeToDocument(details);
        }

        EmploymentApplier.Bump(row, now, actor.UserId);
        applier.RaiseFor(SelfServiceNames.ServiceUpdated, "hrm.service_request", row.Id, now, actor.UserId, new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["request_id"] = row.Id,
            ["company_id"] = row.CompanyId,
            ["request_no"] = row.RequestNo,
            ["kind"] = row.Kind,
            ["kind_label"] = kindName is null ? null : new { en = kindName.En, ur = kindName.Ur },
            ["status"] = row.Status,
            ["requested_by_user_id"] = row.CreatedBy,
            ["link"] = "/me/requests",
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict("errors.hrm.concurrency");
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { id = row.Id, status = row.Status, rowVersion = row.RowVersion });
    }
}
