using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Documents;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Documents;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Documents;

/// <summary>
/// The employee document vault (slice S1.24a Build items 1 to 3; FR-HRM-DOC-01, DOC-02, GHR-02, GHR-06, FR-KRN-DOC-01, DOC-03). An entry belongs to one employment and has a type
/// (an item of the option list <c>hrm.document_types</c>). Files are attached through the kernel file API under the owner type <c>hrm.employee_documents</c> (scanned before use)
/// and handed in here; a hand-in checks the file (clean, PDF, JPEG or PNG, within <c>hrm.documents.max_mb</c>, marked sensitive so every download is in the access log). HR verifies
/// or rejects with a reason (never its own paper); the employee is told. Who sees an entry is <see cref="VaultAccess"/>. Removing hides an entry; its files stay under retention.
/// The generated writes of the table are closed. Dates are the company's (injected clock, the company's time zone).
/// </summary>
internal sealed class DocumentVaultService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    ISettings settings,
    IRecordFiles recordFiles,
    IOptionListAdministration lists,
    VaultAccess access,
    EmploymentApplier applier) : IDocumentVaultService
{
    private const int MostRows = 5000;
    private const int PageLimit = 200;
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];
    private static readonly string[] HandInFrom = [VaultStatuses.Requested, VaultStatuses.Rejected]; // a handed-in or verified paper is not handed in again (review M1)

    private DbContextScopeSource Source => access.Source;

    // ------------------------------------------------------------------ reads

    public async Task<PeopleResult> ListAsync(VaultQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(VaultPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var types = await access.TypesAsync(cancellationToken).ConfigureAwait(false);
        var q = await scope.ApplyAsync(db.Set<EmployeeDocument>().AsNoTracking().Where(d => d.Status != VaultStatuses.Removed), EmployeeDocumentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var user = actor.UserId;
        if (query.EmploymentId is { } employmentId)
        {
            q = q.Where(d => d.EmploymentId == employmentId);
        }

        if (query.Mine)
        {
            q = q.Where(d => db.Set<Employment>().Any(e => e.Id == d.EmploymentId && e.UserRef == user));
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            q = q.Where(d => d.Status == query.Status);
        }

        if (!string.IsNullOrEmpty(query.DocumentType))
        {
            q = q.Where(d => d.DocumentType == query.DocumentType);
        }

        // The filters that need the company's own date are exact in memory below; here a window a day wider than any company's date keeps the rows that could match inside the read limit.
        var utcToday = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        if (query.Overdue == true)
        {
            q = q.Where(d => (d.Status == VaultStatuses.Requested || d.Status == VaultStatuses.Rejected) && d.RequestedDueDate != null && d.RequestedDueDate < utcToday.AddDays(2));
        }

        if (query.ExpiringSoon == true)
        {
            var horizon = utcToday.AddDays(VaultRules.MostReminderLead + 2);
            q = q.Where(d => (d.Status == VaultStatuses.Submitted || d.Status == VaultStatuses.Verified) && d.ExpiryDate != null && d.ExpiryDate <= horizon);
        }

        var order = query.ExpiringSoon == true
            ? q.OrderBy(d => d.ExpiryDate).ThenBy(d => d.Id)
            : q.OrderBy(d => d.RequestedDueDate == null).ThenBy(d => d.RequestedDueDate).ThenByDescending(d => d.CreatedAt).ThenBy(d => d.Id);
        var pageSize = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 1, PageLimit);
        var page = Math.Max(1, query.Page);

        // Filters that need the company's own date, and rows whose visibility differs row by row, are decided in memory over at most MostRows rows.
        var plan = await FieldPlanAsync(cancellationToken).ConfigureAwait(false);
        var inMemory = query.Overdue is not null || query.ExpiringSoon is not null || plan.Uniform is null;
        List<EmployeeDocument> rows;
        int total;
        if (!inMemory)
        {
            var hidden = types.Values.Where(t => plan.Uniform!.Of(t.Restricted ? VaultAccess.RestrictedKey : VaultAccess.PersonalKey) < FieldAccessLevel.ReadOnly).Select(t => t.Code).ToList();
            var hrOnly = types.Values.Where(t => t.HrOnly).Select(t => t.Code).ToList();
            var verified = await permissions.HasPermissionAsync(VaultPermissions.Verify, cancellationToken).ConfigureAwait(false)
                ? await scope.ApplyActionAsync(db.Set<EmployeeDocument>().AsNoTracking(), EmployeeDocumentAccess.Scope, VaultPermissions.Verify, Source, cancellationToken).ConfigureAwait(false) // of the paper's company (S1.84c, R-2600)
                : db.Set<EmployeeDocument>().AsNoTracking().Where(d => false);
            var visible = order.Where(d => !hidden.Contains(d.DocumentType)
                && !(hrOnly.Contains(d.DocumentType) && db.Set<Employment>().Any(e => e.Id == d.EmploymentId && e.UserRef == user) && !verified.Any(v => v.Id == d.Id)));
            total = await visible.CountAsync(cancellationToken).ConfigureAwait(false);
            rows = await visible.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var all = await order.Take(MostRows).ToListAsync(cancellationToken).ConfigureAwait(false);
            var seen = await access.VisibleAsync(all, types, cancellationToken).ConfigureAwait(false);
            var todays = await TodaysAsync(seen.Select(r => r.CompanyId), cancellationToken).ConfigureAwait(false);
            if (query.Overdue is { } wantOverdue)
            {
                seen = [.. seen.Where(r => VaultRules.IsOverdue(r.Status, r.RequestedDueDate, todays[r.CompanyId]) == wantOverdue)];
            }

            if (query.ExpiringSoon is { } wantSoon)
            {
                seen = [.. seen.Where(r => (ExpiresSoon(r, types, todays[r.CompanyId]) == wantSoon))];
            }

            total = seen.Count;
            rows = [.. seen.Skip((page - 1) * pageSize).Take(pageSize)];
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new VaultPage(await EntriesAsync(rows, types, cancellationToken).ConfigureAwait(false), total));
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(VaultPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var types = await access.TypesAsync(cancellationToken).ConfigureAwait(false);
        var row = await VisibleRowAsync(id, types, "read", cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        // A view by anyone but the employee of a paper that has a file is in the access log, before the answer (GHR-02).
        if (row.FileId is not null && !await access.IsOwnAsync(row.EmploymentId, cancellationToken).ConfigureAwait(false))
        {
            await accessLog.RecordAsync("hrm.employee_documents", row.Id, ["file_id"], "view", 1, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: (await EntriesAsync([row], types, cancellationToken).ConfigureAwait(false))[0]);
    }

    public async Task<PeopleResult> TypesAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(VaultPermissions.Read, cancellationToken).ConfigureAwait(false)
            && !await permissions.HasPermissionAsync(VaultPermissions.Create, cancellationToken).ConfigureAwait(false)
            && !await permissions.HasPermissionAsync(VaultPermissions.Request, cancellationToken).ConfigureAwait(false)
            && !await permissions.HasPermissionAsync(VaultPermissions.ManageTypes, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var detail = await ListDetailAsync(cancellationToken).ConfigureAwait(false);
        var hr = await permissions.HasPermissionAsync(VaultPermissions.Verify, cancellationToken).ConfigureAwait(false);
        var items = (detail?.Items ?? []).Select(i => ViewOf(VaultRules.TypeOf(i.Code, VaultAccess.LabelOf(i.Label), i.Attributes ?? default, i.IsActive, i.Id, i.RowVersion))).ToList();
        if (!hr)
        {
            items = [.. items.Where(i => i.IsActive && !i.HrOnly)];
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    // ------------------------------------------------------------------ writes: entries

    public async Task<PeopleResult> CreateAsync(VaultCreate request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(VaultPermissions.Create, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var types = await access.TypesAsync(cancellationToken).ConfigureAwait(false);
        var typeCode = request.DocumentType?.Trim();
        if (string.IsNullOrEmpty(typeCode))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["documentType"] = [VaultErrors.TypeRequired] });
        }

        if (!types.TryGetValue(typeCode, out var type) || !type.IsActive)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["documentType"] = [VaultErrors.TypeUnknown] });
        }

        var (employment, failure) = await EmploymentAsync(request.EmploymentId, "create", cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return failure!;
        }

        var errors = VaultRules.CheckDates(request.IssueDate, request.ExpiryDate, type.Expires, handingIn: false);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var row = new EmployeeDocument
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = employment.CompanyId,
            EmploymentId = employment.Id,
            DocumentType = type.Code,
            Title = Clean(request.Title, 200),
            IssueDate = request.IssueDate,
            ExpiryDate = request.ExpiryDate,
            Status = VaultStatuses.Requested,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!await access.VisibleAsync(row, types, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        db.Add(row);
        return await SaveAsync(row, PeopleOutcome.Created, types, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SubmitAsync(Guid id, VaultSubmit request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(VaultPermissions.Update, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var types = await access.TypesAsync(cancellationToken).ConfigureAwait(false);
        var row = await VisibleRowAsync(id, types, "update", cancellationToken, tracked: true).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (Array.IndexOf(HandInFrom, row.Status) < 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(VaultErrors.WrongStatus);
        }

        var type = VaultAccess.TypeOrDefault(types, row.DocumentType);
        var issue = request.IssueDate ?? row.IssueDate;
        var expiry = request.ExpiryDate ?? row.ExpiryDate;
        var errors = VaultRules.CheckDates(issue, expiry, type.Expires, handingIn: true);
        if (errors.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(errors);
        }

        var file = await CheckFileAsync(row, cancellationToken).ConfigureAwait(false);
        if (file.Failure is not null)
        {
            db.ChangeTracker.Clear();
            return file.Failure;
        }

        var now = clock.UtcNow;
        row.FileId = file.File!.Id;
        row.IssueDate = issue;
        row.ExpiryDate = expiry;
        row.Title = request.Title is null ? row.Title : Clean(request.Title, 200);
        row.Status = VaultStatuses.Submitted;
        row.SubmittedAt = now;
        row.VerifiedAt = null;
        row.VerifiedBy = null;
        row.RejectedReason = null;
        EmploymentApplier.Bump(row, now, actor.UserId);
        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        Raise(VaultEvents.Submitted, row, employment, type, now, extra: null);
        return await SaveAsync(row, PeopleOutcome.Done, types, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> VerifyAsync(Guid id, VaultVerify request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (row, failure, types, employment) = await DecisionRowAsync(id, request.RowVersion, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return failure!;
        }

        var current = (await recordFiles.CurrentDetailsAsync(VaultEvents.OwnerType, row.Id, null, cancellationToken).ConfigureAwait(false)).FirstOrDefault(f => f.Id == row.FileId);
        if (current is not { Status: FileStatuses.Clean })
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(VaultErrors.FileNotClean);
        }

        var now = clock.UtcNow;
        row.Status = VaultStatuses.Verified;
        row.VerifiedBy = actor.UserId;
        row.VerifiedAt = now;
        row.RejectedReason = null;
        EmploymentApplier.Bump(row, now, actor.UserId);
        Raise(VaultEvents.Verified, row, employment!, VaultAccess.TypeOrDefault(types!, row.DocumentType), now, extra: null);
        return await SaveAsync(row, PeopleOutcome.Done, types!, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RejectAsync(Guid id, VaultReject request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > VaultRules.MostRequestNote)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [VaultErrors.ReasonRequired] });
        }

        var (row, failure, types, employment) = await DecisionRowAsync(id, request.RowVersion, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return failure!;
        }

        var now = clock.UtcNow;
        row.Status = VaultStatuses.Rejected;
        row.RejectedReason = reason;
        row.VerifiedBy = null;
        row.VerifiedAt = null;
        EmploymentApplier.Bump(row, now, actor.UserId);
        Raise(VaultEvents.Rejected, row, employment!, VaultAccess.TypeOrDefault(types!, row.DocumentType), now, extra: new() { ["reason"] = reason });
        return await SaveAsync(row, PeopleOutcome.Done, types!, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> RemoveAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(VaultPermissions.Remove, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var types = await access.TypesAsync(cancellationToken).ConfigureAwait(false);
        var row = await VisibleRowAsync(id, types, "delete", cancellationToken, tracked: true).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        // HR may remove any entry; an employee only a paper they filed themselves, and not one HR has verified.
        var hr = await access.VerifiesAsync(row, cancellationToken).ConfigureAwait(false);
        if (!hr && (row.RequestedBy is not null || row.CreatedBy != actor.UserId || row.Status == VaultStatuses.Verified)) // only a paper the employee filed themselves (review M4)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Forbidden();
        }

        row.Status = VaultStatuses.Removed;
        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        var result = await SaveAsync(row, PeopleOutcome.NoContent, types, cancellationToken).ConfigureAwait(false);
        return result.Outcome == PeopleOutcome.NoContent ? new PeopleResult(PeopleOutcome.NoContent) : result;
    }

    // ------------------------------------------------------------------ writes: requests

    public async Task<PeopleResult> RequestAsync(DocumentRequestInput request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(VaultPermissions.Request, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var ids = (request.EmploymentIds ?? []).Where(i => i != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentIds"] = [VaultErrors.SelectionEmpty] });
        }

        if (ids.Count > VaultRules.MostPerRequest)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentIds"] = [VaultErrors.SelectionTooLarge] });
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var types = await access.TypesAsync(cancellationToken).ConfigureAwait(false);
        var typeCode = request.DocumentType?.Trim();
        DocumentTypeInfo? type = null;
        if (string.IsNullOrEmpty(typeCode))
        {
            errors["documentType"] = [VaultErrors.TypeRequired];
        }
        else if (!types.TryGetValue(typeCode, out type) || !type.IsActive)
        {
            errors["documentType"] = [VaultErrors.TypeUnknown];
        }

        if (request.DueDate is null)
        {
            errors["dueDate"] = [VaultErrors.DueRequired];
        }

        var note = Clean(request.Note, VaultRules.MostRequestNote + 1);
        if (note is { Length: > VaultRules.MostRequestNote })
        {
            errors["note"] = [VaultErrors.NoteTooLong];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var now = clock.UtcNow;
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var todays = await TodaysAsync(employments.Select(e => e.CompanyId), cancellationToken).ConfigureAwait(false);
        var created = new List<Guid>();
        var skipped = new List<Guid>();
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended('hrm.document_request', 0))", cancellationToken).ConfigureAwait(false);
        foreach (var id in ids)
        {
            var employment = employments.Find(e => e.Id == id);
            var probe = employment is null ? null : new EmployeeDocument { CompanyId = employment.CompanyId, EmploymentId = employment.Id, DocumentType = type!.Code };
            // Another company's, an unknown or an out-of-scope employment is not found: nothing says whether it exists.
            if (employment is null || probe is null || !await access.InScopeAsync(probe, "create", cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (!CurrentStatuses.Contains(employment.Status))
            {
                return PeopleResult.Conflict(VaultErrors.EmploymentClosed);
            }

            if (request.DueDate!.Value < todays[employment.CompanyId])
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["dueDate"] = [VaultErrors.DueInPast] });
            }

            var open = await db.Set<EmployeeDocument>().AsNoTracking().AnyAsync(d => d.EmploymentId == id && d.DocumentType == type!.Code && d.RequestedBy != null
                && (d.Status == VaultStatuses.Requested || d.Status == VaultStatuses.Rejected), cancellationToken).ConfigureAwait(false);
            if (open)
            {
                skipped.Add(id);
                continue;
            }

            var row = new EmployeeDocument
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = employment.CompanyId,
                EmploymentId = id,
                DocumentType = type!.Code,
                Status = VaultStatuses.Requested,
                RequestedDueDate = request.DueDate,
                RequestNote = note,
                RequestedBy = actor.UserId,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(row);
            Raise(VaultEvents.Requested, row, employment, type, now, extra: new() { ["due_date"] = Iso(request.DueDate.Value) });
            created.Add(row.Id);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new DocumentRequestResult(created, skipped));
    }

    // ------------------------------------------------------------------ writes: types

    public async Task<PeopleResult> SaveTypeAsync(string? code, DocumentTypeWrite request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(VaultPermissions.ManageTypes, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = VaultRules.CheckType(request);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var detail = await ListDetailAsync(cancellationToken).ConfigureAwait(false);
        if (detail is null)
        {
            return PeopleResult.NotFound;
        }

        try
        {
            if (code is null)
            {
                var newCode = request.Code?.Trim();
                if (string.IsNullOrEmpty(newCode))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["code"] = [VaultErrors.TypeRequired] });
                }

                var attributes = VaultRules.AttributesOf(request.Category ?? VaultRules.Other, request.Expires ?? false, request.ReminderDays, request.FieldClass ?? VaultRules.Personal, request.HrOnly ?? false);
                await lists.AddItemAsync(detail.Id, new OptionItemCreate(newCode, new Names(request.LabelEn, request.LabelUr), request.IsActive, JsonSerializer.SerializeToElement(attributes)), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var item = detail.Items.FirstOrDefault(i => string.Equals(i.Code, code, StringComparison.OrdinalIgnoreCase));
                if (item is null)
                {
                    return PeopleResult.NotFound;
                }

                if (request.RowVersion is not { } expected)
                {
                    return PeopleResult.Invalid(PersonService.RowVersionRequired);
                }

                if (item.RowVersion != expected)
                {
                    return PeopleResult.Conflict(PersonService.Concurrency);
                }

                var current = VaultRules.TypeOf(item.Code, VaultAccess.LabelOf(item.Label), item.Attributes ?? default, item.IsActive, item.Id, item.RowVersion);
                var attributes = VaultRules.AttributesOf(request.Category ?? current.Category, request.Expires ?? current.Expires, request.ReminderDays ?? current.ReminderDays, request.FieldClass ?? current.FieldClass, request.HrOnly ?? current.HrOnly);
                var label = new Names(request.LabelEn ?? item.Label.En, request.LabelUr ?? item.Label.Ur);
                await lists.EditItemAsync(detail.Id, item.Id, new OptionItemEdit(label, request.IsActive ?? item.IsActive, expected, JsonSerializer.SerializeToElement(attributes)), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (MetadataRefusedException ex)
        {
            return ex.Status == 409 ? PeopleResult.Conflict(ex.ErrorKey) : ex.Field is { } field
                ? PeopleResult.Fields(new Dictionary<string, string[]> { [field] = [ex.ErrorKey] })
                : PeopleResult.Invalid(ex.ErrorKey);
        }

        var types = await TypesAsync(cancellationToken).ConfigureAwait(false);
        return code is null ? new PeopleResult(PeopleOutcome.Created, Body: types.Body) : types;
    }

    // ------------------------------------------------------------------ helpers

    private async Task<OptionListDetail?> ListDetailAsync(CancellationToken cancellationToken)
    {
        var list = (await lists.ListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(l => string.Equals(l.Code, VaultEvents.TypeList, StringComparison.OrdinalIgnoreCase));
        return list is null ? null : await lists.GetAsync(list.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FieldAccessPlan<EmployeeDocument>> FieldPlanAsync(CancellationToken cancellationToken) =>
        await fields.PlanAsync(VaultAccess.PaperFields, EmployeeDocumentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);

    private static string? Clean(string? text, int most)
    {
        var trimmed = text?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length > most ? trimmed[..most] : trimmed;
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static bool ExpiresSoon(EmployeeDocument row, IReadOnlyDictionary<string, DocumentTypeInfo> types, DateOnly today)
    {
        var left = VaultRules.DaysLeft(row.ExpiryDate, today);
        var intervals = VaultAccess.TypeOrDefault(types, row.DocumentType).ReminderDays ?? VaultRules.DefaultReminderDays;
        return left is { } days && row.Status is VaultStatuses.Submitted or VaultStatuses.Verified && days >= 0 && days <= (intervals.Count == 0 ? 0 : intervals.Max());
    }

    private async Task<Dictionary<Guid, DateOnly>> TodaysAsync(IEnumerable<Guid> companies, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var result = new Dictionary<Guid, DateOnly>();
        foreach (var company in companies.Distinct())
        {
            result[company] = await applier.TodayAsync(company, now, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>An entry the caller may see (and, for an action other than read, act on), or null.</summary>
    private async Task<EmployeeDocument?> VisibleRowAsync(Guid id, IReadOnlyDictionary<string, DocumentTypeInfo> types, string action, CancellationToken cancellationToken, bool tracked = false)
    {
        var query = db.Set<EmployeeDocument>().Where(d => d.Id == id && d.Status != VaultStatuses.Removed);
        var row = await (tracked ? query : query.AsNoTracking()).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null || !await access.InScopeAsync(row, "read", cancellationToken).ConfigureAwait(false) || !await access.VisibleAsync(row, types, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return action == "read" || await access.InScopeAsync(row, action, cancellationToken).ConfigureAwait(false) ? row : null;
    }

    private async Task<(EmployeeDocument? Row, PeopleResult? Failure, IReadOnlyDictionary<string, DocumentTypeInfo>? Types, Employment? Employment)> DecisionRowAsync(Guid id, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(VaultPermissions.Verify, cancellationToken).ConfigureAwait(false))
        {
            return (null, PeopleResult.Forbidden(), null, null);
        }

        if (rowVersion is not { } expected)
        {
            return (null, PeopleResult.Invalid(PersonService.RowVersionRequired), null, null);
        }

        var types = await access.TypesAsync(cancellationToken).ConfigureAwait(false);
        var row = await VisibleRowAsync(id, types, "update", cancellationToken, tracked: true).ConfigureAwait(false);
        if (row is null)
        {
            return (null, PeopleResult.NotFound, null, null);
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.Conflict(PersonService.Concurrency), null, null);
        }

        if (row.Status != VaultStatuses.Submitted)
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.Conflict(VaultErrors.WrongStatus), null, null);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == row.EmploymentId, cancellationToken).ConfigureAwait(false);
        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            db.ChangeTracker.Clear();
            return (null, PeopleResult.Forbidden(VaultErrors.OwnPaper), null, null); // nobody verifies or rejects their own paper (FR-XM-32)
        }

        return (row, null, types, employment);
    }

    /// <summary>The usable current file of the entry, or the reason there is none (no file, infected or still being scanned, wrong kind, too large, not marked sensitive).</summary>
    private async Task<(RecordFileInfo? File, PeopleResult? Failure)> CheckFileAsync(EmployeeDocument row, CancellationToken cancellationToken)
    {
        var files = await recordFiles.CurrentDetailsAsync(VaultEvents.OwnerType, row.Id, null, cancellationToken).ConfigureAwait(false);
        if (files.Count == 0)
        {
            return (null, PeopleResult.Conflict(VaultErrors.NoFile));
        }

        var head = files[0];
        if (head.Status is FileStatuses.Infected or FileStatuses.Quarantined)
        {
            return (null, PeopleResult.Conflict(VaultErrors.FileNotClean));
        }

        var allowed = (await ListSettingAsync("hrm.documents.allowed_types", row.CompanyId, cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        if (VaultRules.FileKind(head.ContentType) is not { } kind || !allowed.Contains(kind))
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = [VaultErrors.FileNotAllowed] }));
        }

        var maxMb = (await settings.GetAsync("hrm.documents.max_mb", new SettingContext(row.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value;
        var limit = (maxMb.ValueKind == JsonValueKind.Number ? maxMb.GetInt32() : 10) * 1024L * 1024L;
        if (head.SizeBytes > limit)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = [VaultErrors.FileTooLarge] }));
        }

        if (!head.IsSensitive)
        {
            return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = [VaultErrors.FileNotSensitive] }));
        }

        return (head, null);
    }

    private async Task<IReadOnlyList<string>> ListSettingAsync(string key, Guid company, CancellationToken cancellationToken)
    {
        var value = (await settings.GetAsync(key, new SettingContext(company, null), cancellationToken).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)] : [];
    }

    /// <summary>The employment the entry is for: the one named, else the caller's own (exactly one current), inside the data scope for the action.</summary>
    private async Task<(Employment? Employment, PeopleResult? Failure)> EmploymentAsync(Guid? employmentId, string action, CancellationToken cancellationToken)
    {
        Employment? employment;
        if (employmentId is { } id && id != Guid.Empty)
        {
            employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var user = actor.UserId;
            var own = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.EmployeeNo).Take(2).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (own.Count != 1)
            {
                return (null, PeopleResult.Fields(new Dictionary<string, string[]> { ["employmentId"] = [VaultErrors.SelectionEmpty] }));
            }

            employment = own[0];
        }

        var probe = employment is null ? null : new EmployeeDocument { CompanyId = employment.CompanyId, EmploymentId = employment.Id };
        if (employment is null || probe is null || !await access.InScopeAsync(probe, action, cancellationToken).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        return CurrentStatuses.Contains(employment.Status) ? (employment, null) : (null, PeopleResult.Conflict(VaultErrors.EmploymentClosed));
    }

    private void Raise(string type, EmployeeDocument row, Employment employment, DocumentTypeInfo documentType, DateTimeOffset now, Dictionary<string, object?>? extra)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["document_id"] = row.Id,
            ["employment_id"] = employment.Id,
            ["company_id"] = row.CompanyId,
            ["employee_no"] = employment.EmployeeNo,
            ["employee_user_id"] = documentType.HrOnly && type != VaultEvents.Submitted ? null : employment.UserRef, // an "HR only" paper is not announced to the employee
            ["document_type"] = documentType.Label.TryGetValue("en", out var en) ? en : documentType.Code,
            ["link"] = type is VaultEvents.Submitted ? $"/people/documents?paper={row.Id}" : $"/me/documents?paper={row.Id}",
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                payload[key] = value;
            }
        }

        applier.RaiseFor(type, "hrm.employee_document", row.Id, now, actor.UserId, payload);
    }

    private async Task<PeopleResult> SaveAsync(EmployeeDocument row, PeopleOutcome outcome, IReadOnlyDictionary<string, DocumentTypeInfo> types, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }

        if (outcome == PeopleOutcome.NoContent)
        {
            return new PeopleResult(PeopleOutcome.NoContent);
        }

        return new PeopleResult(outcome, Body: (await EntriesAsync([row], types, cancellationToken).ConfigureAwait(false))[0]);
    }

    private async Task<IReadOnlyList<VaultEntry>> EntriesAsync(IReadOnlyList<EmployeeDocument> rows, IReadOnlyDictionary<string, DocumentTypeInfo> types, CancellationToken cancellationToken)
    {
        var employmentIds = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken).ConfigureAwait(false);
        var personIds = employments.Values.Select(e => e.PersonId).Distinct().ToList();
        var persons = await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken).ConfigureAwait(false);
        var todays = await TodaysAsync(rows.Select(r => r.CompanyId), cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r =>
        {
            var employment = employments[r.EmploymentId];
            var name = persons.TryGetValue(employment.PersonId, out var p) ? string.Join(' ', new[] { p.FirstName, p.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))) : null;
            var type = VaultAccess.TypeOrDefault(types, r.DocumentType);
            var today = todays[r.CompanyId];
            var status = r.Status is VaultStatuses.Submitted or VaultStatuses.Verified && r.ExpiryDate is { } e && e < today ? VaultStatuses.Expired : r.Status;
            return new VaultEntry(r.Id, r.EmploymentId, employment.EmployeeNo, name, r.DocumentType, type.Label, type.Category, type.FieldClass, status, r.Title, r.IssueDate, r.ExpiryDate,
                r.RequestedDueDate, r.RequestNote, r.RejectedReason, r.FileId, r.SubmittedAt, r.VerifiedAt, VaultRules.IsOverdue(r.Status, r.RequestedDueDate, today), VaultRules.DaysLeft(r.ExpiryDate, today), r.RowVersion);
        })];
    }

    private static DocumentTypeView ViewOf(DocumentTypeInfo t) => new(t.Code, t.Label, t.Category, t.Expires, t.ReminderDays, t.FieldClass, t.HrOnly, t.IsActive, t.IsSystem, t.ItemId, t.RowVersion);
}
