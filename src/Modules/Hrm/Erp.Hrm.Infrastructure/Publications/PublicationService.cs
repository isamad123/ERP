using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Publications;
using Erp.Hrm.Contracts.Publications;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Org;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Publications;

/// <summary>
/// Policy publications (slice S1.24c Build items 9 and 10; FR-HRM-DOC-06, FR-XM-05). HR makes a draft (the PDF, titles in two languages, the audience rule of the S1.23a attributes), publishes it to
/// the people the rule reaches (company, location, branch, grade, employee type, unit), replaces it by a new version that asks again, or withdraws it. An employee sees what reaches them and accepts it
/// ("I have read and accept", no signature); HR sees per publication the audience, who accepted and who has not, and the percent. A published publication never changes (database rule).
/// </summary>
internal sealed class PublicationService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IAttachmentUploader uploader,
    IRecordFiles recordFiles,
    IOrgStructure org,
    EmploymentApplier applier,
    PublicationUploading uploading) : IPublicationService
{
    private const int MostRows = 2000;

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ reads

    public async Task<PeopleResult> ListAsync(PublicationQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(PublicationPermissions.Read, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<PolicyPublication>().AsNoTracking(), PolicyPublicationAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        if (query.CompanyId is { } company)
        {
            q = q.Where(p => p.CompanyId == company);
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            q = q.Where(p => p.Status == query.Status);
        }

        if (!string.IsNullOrEmpty(query.PolicyCode))
        {
            q = q.Where(p => p.PolicyCode == query.PolicyCode);
        }

        var total = await q.CountAsync(cancellationToken).ConfigureAwait(false);
        var pageSize = Math.Clamp(query.PageSize <= 0 ? 50 : query.PageSize, 1, 200);
        var rows = await q.OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id).Skip((Math.Max(1, query.Page) - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new PublicationPage(await EntriesAsync(rows, cancellationToken).ConfigureAwait(false), total));
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await HrRowAsync(id, "read", false, cancellationToken).ConfigureAwait(false);
        return row is null ? PeopleResult.NotFound : new PeopleResult(PeopleOutcome.Done, Body: (await EntriesAsync([row], cancellationToken).ConfigureAwait(false))[0]);
    }

    public async Task<PeopleResult> ReportAsync(Guid id, CancellationToken cancellationToken)
    {
        var row = await HrRowAsync(id, "read", false, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        var today = await applier.TodayAsync(row.CompanyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var people = await PeopleAsync(row, today, cancellationToken).ConfigureAwait(false);
        var done = people.Where(p => p.AcknowledgedAt is not null).OrderBy(p => p.EmployeeNo, StringComparer.Ordinal).ToList();
        var notYet = people.Where(p => p.AcknowledgedAt is null).OrderBy(p => p.Unit.GetValueOrDefault("en") ?? string.Empty, StringComparer.Ordinal).ThenBy(p => p.EmployeeNo, StringComparer.Ordinal).ToList();
        var entry = (await EntriesAsync([row], cancellationToken).ConfigureAwait(false))[0];
        return new PeopleResult(PeopleOutcome.Done, Body: new PublicationReport(entry, people.Count, done.Count, notYet.Count, PublicationRules.Percent(done.Count, people.Count), notYet, done));
    }

    /// <summary>The people of a publication's audience (still in it) with the unit of their assignment on the date and whether and when they accepted. Also the rows of the export.</summary>
    internal async Task<List<PublicationPerson>> PeopleAsync(PolicyPublication row, DateOnly today, CancellationToken ct)
    {
        var audience = await db.Set<PolicyAudience>().AsNoTracking().Where(a => a.PublicationId == row.Id && a.RemovedAt == null).ToListAsync(ct).ConfigureAwait(false);
        var ids = audience.Select(a => a.EmploymentId).ToList();
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
        var personIds = employments.Values.Select(e => e.PersonId).Distinct().ToList();
        var persons = await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var acks = await db.Set<PolicyAcknowledgement>().AsNoTracking().Where(a => a.PublicationId == row.Id).ToDictionaryAsync(a => a.EmploymentId, a => a.AcknowledgedAt, ct).ConfigureAwait(false);
        var units = (await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => ids.Contains(a.EmploymentId) && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today)).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(a => a.EmploymentId).ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.ValidFrom).First().OrgUnitId);
        var names = (await org.FindAsync(OrgRecordKind.OrgUnit, [.. units.Values.Distinct()], ct).ConfigureAwait(false)).ToDictionary(r => r.Id, r => r.Name);
        return [.. audience.Where(a => employments.ContainsKey(a.EmploymentId)).Select(a =>
        {
            var employment = employments[a.EmploymentId];
            var name = persons.TryGetValue(employment.PersonId, out var p) ? string.Join(' ', new[] { p.FirstName, p.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))) : null;
            Guid? unit = units.TryGetValue(a.EmploymentId, out var u) ? u : null;
            IReadOnlyDictionary<string, string> unitName = unit is { } id && names.TryGetValue(id, out var n) ? n : new Dictionary<string, string>();
            return new PublicationPerson(a.EmploymentId, employment.EmployeeNo, name, unit, unitName, acks.TryGetValue(a.EmploymentId, out var at) ? at : null);
        })];
    }

    // ------------------------------------------------------------------ drafts

    public async Task<PeopleResult> CreateAsync(PublicationWrite write, PublicationFile? file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(PublicationPermissions.Create, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (write.CompanyId is not { } company || company == Guid.Empty)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = [PublicationErrors.CompanyRequired] });
        }

        var errors = Check(write, requireAll: true, file);
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if ((await org.FindAsync(OrgRecordKind.Company, [company], cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            return PeopleResult.NotFound; // a company of this customer only
        }

        var now = clock.UtcNow;
        var row = new PolicyPublication
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = company,
            PolicyCode = write.PolicyCode!.Trim(),
            Version = 1,
            TitleI18n = JsonSerializer.SerializeToDocument(Clean(write.Title!)),
            AudienceRule = JsonSerializer.SerializeToDocument(write.AudienceRule ?? LetterlessEmpty),
            RequiresAck = write.RequiresAck ?? true,
            Status = PublicationStatuses.Draft,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        if (!await scope.AllowsAsync(row, PolicyPublicationAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await db.Set<PolicyPublication>().AsNoTracking().AnyAsync(p => p.CompanyId == company && p.PolicyCode == row.PolicyCode, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["policyCode"] = [PublicationErrors.CodeExists] });
        }

        var stored = await StoreAsync(row.Id, company, file!, null, cancellationToken).ConfigureAwait(false);
        if (stored.Failure is not null)
        {
            return stored.Failure;
        }

        row.FileId = stored.FileId;
        db.Add(row);
        return await SaveAsync(row, PeopleOutcome.Created, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, PublicationWrite write, PublicationFile? file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(PublicationPermissions.Update, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await HrRowAsync(id, "update", true, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (write.RowVersion is not { } expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (row.Status != PublicationStatuses.Draft)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PublicationErrors.WrongStatus);
        }

        var errors = Check(write, requireAll: false, file);
        if (errors.Count > 0)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(errors);
        }

        if (write.Title is not null)
        {
            row.TitleI18n = JsonSerializer.SerializeToDocument(Clean(write.Title));
        }

        if (write.AudienceRule is { } rule)
        {
            row.AudienceRule = JsonSerializer.SerializeToDocument(rule);
        }

        if (write.RequiresAck is { } ack)
        {
            row.RequiresAck = ack;
        }

        if (file is not null)
        {
            var own = (await recordFiles.CurrentAsync(PublicationEvents.OwnerType, row.Id, null, cancellationToken).ConfigureAwait(false)).Contains(row.FileId);
            var stored = await StoreAsync(row.Id, row.CompanyId, file, own ? row.FileId : null, cancellationToken).ConfigureAwait(false);
            if (stored.Failure is not null)
            {
                db.ChangeTracker.Clear();
                return stored.Failure;
            }

            row.FileId = stored.FileId;
        }

        EmploymentApplier.Bump(row, clock.UtcNow, actor.UserId);
        return await SaveAsync(row, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> NewVersionAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PublicationPermissions.Create, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var old = await HrRowAsync(id, "create", false, cancellationToken).ConfigureAwait(false);
        if (old is null)
        {
            return PeopleResult.NotFound;
        }

        if (old.Status != PublicationStatuses.Published || old.PolicyCode is null)
        {
            return PeopleResult.Conflict(PublicationErrors.WrongStatus);
        }

        var newest = await db.Set<PolicyPublication>().AsNoTracking().Where(p => p.CompanyId == old.CompanyId && p.PolicyCode == old.PolicyCode).MaxAsync(p => p.Version, cancellationToken).ConfigureAwait(false);
        if (newest != old.Version)
        {
            return PeopleResult.Conflict(await db.Set<PolicyPublication>().AsNoTracking().AnyAsync(p => p.SupersedesId == old.Id && p.Status == PublicationStatuses.Draft, cancellationToken).ConfigureAwait(false)
                ? PublicationErrors.NewVersionOpen : PublicationErrors.NotLatest);
        }

        var now = clock.UtcNow;
        var row = new PolicyPublication
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = old.CompanyId,
            PolicyCode = old.PolicyCode,
            Version = old.Version + 1,
            SupersedesId = old.Id,
            TitleI18n = JsonSerializer.SerializeToDocument(old.TitleI18n.RootElement),
            AudienceRule = JsonSerializer.SerializeToDocument(old.AudienceRule.RootElement),
            RequiresAck = old.RequiresAck,
            FileId = old.FileId, // until the new file is sent; publishing needs one
            Status = PublicationStatuses.Draft,
            CreatedAt = now,
            CreatedBy = actor.UserId,
            UpdatedAt = now,
            UpdatedBy = actor.UserId,
            RowVersion = 1,
        };
        db.Add(row);
        return await SaveAsync(row, PeopleOutcome.Created, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ publish and withdraw

    public async Task<PeopleResult> PublishAsync(Guid id, long? rowVersion, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PublicationPermissions.Publish, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (rowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var row = await HrRowAsync(id, "update", true, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (row.Status != PublicationStatuses.Draft)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PublicationErrors.WrongStatus);
        }

        if (!(await recordFiles.CurrentAsync(PublicationEvents.OwnerType, row.Id, null, cancellationToken).ConfigureAwait(false)).Contains(row.FileId))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(row.SupersedesId is null ? PublicationErrors.FileRequired : PublicationErrors.NoNewFile);
        }

        var parsed = PublicationRules.ParseRule(row.AudienceRule.RootElement);
        if (parsed.Rule is null)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["audienceRule"] = [parsed.Error ?? PublicationErrors.RuleInvalid] });
        }

        var now = clock.UtcNow;
        var today = await applier.TodayAsync(row.CompanyId, now, cancellationToken).ConfigureAwait(false);
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult? refused = null;
            await strategy.ExecuteAsync(async () =>
            {
                refused = null;
                await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                var change = await PublicationAudience.RefreshAsync(db, org, row, today, now, actor.UserId, cancellationToken).ConfigureAwait(false);
                if (change.Added.Count == 0)
                {
                    refused = PeopleResult.Conflict(PublicationErrors.EmptyAudience);
                    return;
                }

                row.Status = PublicationStatuses.Published;
                row.PublishedAt = now;
                row.PublishedBy = actor.UserId;
                EmploymentApplier.Bump(row, now, actor.UserId);
                if (row.SupersedesId is { } previous)
                {
                    var prior = await db.Set<PolicyPublication>().FirstOrDefaultAsync(p => p.Id == previous && p.Status == PublicationStatuses.Published, cancellationToken).ConfigureAwait(false);
                    if (prior is not null)
                    {
                        prior.Status = PublicationStatuses.Superseded;
                        EmploymentApplier.Bump(prior, now, actor.UserId);
                    }
                }

                await RaiseAsync(PublicationEvents.Published, row, change.Added.Select(a => a.EmploymentId).ToList(), now, cancellationToken).ConfigureAwait(false);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (refused is not null)
            {
                db.ChangeTracker.Clear();
                return refused;
            }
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

        return new PeopleResult(PeopleOutcome.Done, Body: (await EntriesAsync([row], cancellationToken).ConfigureAwait(false))[0]);
    }

    public async Task<PeopleResult> WithdrawAsync(Guid id, PublicationWithdraw request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(PublicationPermissions.Withdraw, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (request.RowVersion is not { } expected)
        {
            return PeopleResult.Invalid(PersonService.RowVersionRequired);
        }

        var row = await HrRowAsync(id, "update", true, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return PeopleResult.NotFound;
        }

        if (row.RowVersion != expected)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }

        if (row.Status != PublicationStatuses.Published)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PublicationErrors.WrongStatus);
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PublicationErrors.ReasonRequired] });
        }

        var now = clock.UtcNow;
        row.Status = PublicationStatuses.Withdrawn;
        row.WithdrawnAt = now;
        row.WithdrawReason = reason;
        EmploymentApplier.Bump(row, now, actor.UserId);
        return await SaveAsync(row, PeopleOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ the employee

    public async Task<PeopleResult> MineAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PublicationPermissions.Acknowledge, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var user = actor.UserId;
        var mine = await (from a in db.Set<PolicyAudience>().AsNoTracking()
                          join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                          join p in db.Set<PolicyPublication>().AsNoTracking() on a.PublicationId equals p.Id
                          where e.UserRef == user && a.RemovedAt == null && p.Status == PublicationStatuses.Published
                          select new { Publication = p, a.EmploymentId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = mine.Select(m => m.Publication.Id).ToList();
        var acks = await db.Set<PolicyAcknowledgement>().AsNoTracking().Where(a => ids.Contains(a.PublicationId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = mine.OrderByDescending(m => m.Publication.PublishedAt).Select(m =>
        {
            var ack = acks.FirstOrDefault(a => a.PublicationId == m.Publication.Id && a.EmploymentId == m.EmploymentId);
            return new MyPublication(m.Publication.Id, m.Publication.PolicyCode, m.Publication.Version, Titles(m.Publication), m.Publication.PublishedAt, m.Publication.RequiresAck, ack is not null, ack?.AcknowledgedAt, m.Publication.FileId);
        }).ToList();
        return new PeopleResult(PeopleOutcome.Done, Body: new { items });
    }

    public async Task<PeopleResult> AcknowledgeAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(PublicationPermissions.Acknowledge, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var user = actor.UserId;
        var row = await db.Set<PolicyPublication>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken).ConfigureAwait(false);
        var audience = row is null ? null : await (from a in db.Set<PolicyAudience>().AsNoTracking()
                                                   join e in db.Set<Employment>().AsNoTracking() on a.EmploymentId equals e.Id
                                                   where a.PublicationId == id && a.RemovedAt == null && e.UserRef == user
                                                   select a).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null || audience is null)
        {
            return PeopleResult.NotFound; // only a person the publication reaches may see or accept it
        }

        if (row.Status != PublicationStatuses.Published)
        {
            return PeopleResult.Conflict(PublicationErrors.WrongStatus);
        }

        if (!row.RequiresAck)
        {
            return PeopleResult.Conflict(PublicationErrors.NoAcknowledgement);
        }

        var existing = await db.Set<PolicyAcknowledgement>().AsNoTracking().FirstOrDefaultAsync(a => a.PublicationId == id && a.EmploymentId == audience.EmploymentId, cancellationToken).ConfigureAwait(false);
        var at = existing?.AcknowledgedAt;
        if (existing is null)
        {
            var now = clock.UtcNow;
            at = now;
            db.Add(new PolicyAcknowledgement { Id = Guid.CreateVersion7(now), CompanyId = row.CompanyId, PublicationId = id, EmploymentId = audience.EmploymentId, AcknowledgedAt = now, CreatedAt = now, CreatedBy = actor.UserId });
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
            {
                db.ChangeTracker.Clear();
                return pg.SqlState == PostgresErrorCodes.UniqueViolation
                    ? new PeopleResult(PeopleOutcome.Done, Body: new MyPublication(row.Id, row.PolicyCode, row.Version, Titles(row), row.PublishedAt, true, true, now, row.FileId))
                    : PersonService.Refusal(pg);
            }
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new MyPublication(row.Id, row.PolicyCode, row.Version, Titles(row), row.PublishedAt, row.RequiresAck, true, at, row.FileId));
    }

    // ------------------------------------------------------------------ helpers

    private static readonly JsonElement LetterlessEmpty = JsonDocument.Parse("{\"conditions\":[]}").RootElement.Clone();

    private async Task<PolicyPublication?> HrRowAsync(Guid id, string action, bool tracked, CancellationToken ct)
    {
        if (!await permissions.HasPermissionAsync(PublicationPermissions.Read, ct).ConfigureAwait(false))
        {
            return null;
        }

        var query = db.Set<PolicyPublication>().Where(p => p.Id == id);
        var row = await (tracked ? query : query.AsNoTracking()).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return row is not null && await scope.AllowsAsync(row, PolicyPublicationAccess.Scope, action, Source, ct).ConfigureAwait(false) ? row : null;
    }

    private static Dictionary<string, string[]> Check(PublicationWrite write, bool requireAll, PublicationFile? file)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if ((requireAll || write.PolicyCode is not null) && !PublicationRules.CodeOk(write.PolicyCode?.Trim()))
        {
            errors["policyCode"] = [PublicationErrors.CodeRequired];
        }

        if ((requireAll || write.Title is not null) && !PublicationRules.TitleOk(write.Title))
        {
            errors["title"] = [PublicationErrors.TitleRequired];
        }

        if (write.AudienceRule is { } rule && PublicationRules.ParseRule(rule).Error is { } error)
        {
            errors["audienceRule"] = [error];
        }

        if (requireAll && file is null)
        {
            errors["file"] = [PublicationErrors.FileRequired];
        }
        else if (file is not null && !PublicationRules.IsPdf(file))
        {
            errors["file"] = [PublicationErrors.FileNotAllowed];
        }

        return errors;
    }

    private static Dictionary<string, string> Clean(IReadOnlyDictionary<string, string> title) =>
        title.Where(t => t.Key is "en" or "ur" && !string.IsNullOrWhiteSpace(t.Value)).ToDictionary(t => t.Key, t => t.Value.Trim(), StringComparer.Ordinal);

    private static Dictionary<string, string> Clean(JsonElement title) =>
        title.ValueKind == JsonValueKind.Object ? title.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal) : [];

    private static Dictionary<string, string> Titles(PolicyPublication row) => Clean(row.TitleI18n.RootElement);

    private async Task<(Guid FileId, PeopleResult? Failure)> StoreAsync(Guid publicationId, Guid company, PublicationFile file, Guid? replaces, CancellationToken ct)
    {
        try
        {
            using var _ = uploading.Begin(publicationId, company);
            var info = await uploader.UploadAsync(new AttachmentUpload(PublicationEvents.OwnerType, publicationId, file.FileName, file.Content, "policy", null, false, replaces), ct).ConfigureAwait(false);
            return (info.Id, null);
        }
        catch (AttachmentUploadException ex)
        {
            return (Guid.Empty, ex.Status == 403 ? PeopleResult.Forbidden() : PeopleResult.Fields(new Dictionary<string, string[]> { ["file"] = [ex.ErrorKey] }));
        }
    }

    private async Task<PeopleResult> SaveAsync(PolicyPublication row, PeopleOutcome outcome, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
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

        return new PeopleResult(outcome, Body: (await EntriesAsync([row], ct).ConfigureAwait(false))[0]);
    }

    /// <summary>One event per person the publication reaches (they have a user to tell, or the event is raised without one and only the report knows them).</summary>
    internal async Task RaiseAsync(string type, PolicyPublication row, IReadOnlyCollection<Guid> employmentIds, DateTimeOffset now, CancellationToken ct) =>
        await PublicationEventRaiser.RaiseAsync(db, applier, type, row, employmentIds, now, actor.UserId, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<PublicationEntry>> EntriesAsync(IReadOnlyList<PolicyPublication> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var audience = await db.Set<PolicyAudience>().AsNoTracking().Where(a => ids.Contains(a.PublicationId) && a.RemovedAt == null).GroupBy(a => a.PublicationId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct).ConfigureAwait(false);
        var acked = await (from k in db.Set<PolicyAcknowledgement>().AsNoTracking()
                           join a in db.Set<PolicyAudience>().AsNoTracking() on new { k.PublicationId, k.EmploymentId } equals new { a.PublicationId, a.EmploymentId }
                           where ids.Contains(k.PublicationId) && a.RemovedAt == null
                           group k by k.PublicationId into g
                           select new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct).ConfigureAwait(false);
        return [.. rows.Select(r => new PublicationEntry(r.Id, r.CompanyId, r.PolicyCode, r.Version, Titles(r), r.Status, r.RequiresAck, r.AudienceRule.RootElement.Clone(), r.PublishedAt, r.WithdrawnAt, r.WithdrawReason,
            r.SupersedesId, r.FileId, audience.GetValueOrDefault(r.Id), acked.GetValueOrDefault(r.Id), r.RowVersion))];
    }
}

/// <summary>Raises the publication events: one per person with the data the notification texts use.</summary>
internal static class PublicationEventRaiser
{
    public static async Task RaiseAsync(HrmDbContext db, EmploymentApplier applier, string type, PolicyPublication row, IReadOnlyCollection<Guid> employmentIds, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToListAsync(ct).ConfigureAwait(false);
        var titles = row.TitleI18n.RootElement;
        var title = titles.ValueKind == JsonValueKind.Object && titles.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.String ? en.GetString()! : (row.PolicyCode ?? string.Empty);
        foreach (var e in employments)
        {
            applier.RaiseFor(type, "hrm.policy_publication", row.Id, now, actor, new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["publication_id"] = row.Id,
                ["employment_id"] = e.Id,
                ["company_id"] = row.CompanyId,
                ["employee_no"] = e.EmployeeNo,
                ["employee_user_id"] = e.UserRef,
                ["policy_title"] = title,
                ["policy_version"] = row.Version,
                ["link"] = $"/me/letters?policy={row.Id}",
            });
        }
    }
}
