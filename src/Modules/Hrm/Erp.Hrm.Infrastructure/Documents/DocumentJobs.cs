using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Documents;
using Erp.Hrm.Infrastructure.Policies;
using Erp.Hrm.Contracts.Documents;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Documents;

/// <summary>What the two vault jobs share: a context on the chunk's connection, the company's date and settings read once per company and run, the line manager's user.</summary>
internal sealed class DocumentJobContext(IJobExecution job, IClock clock)
{
    public const int Chunk = 500;

    public DateTimeOffset Now { get; } = clock.UtcNow;

    private readonly Dictionary<Guid, DateOnly> _todays = [];
    private readonly Dictionary<(string, Guid), JsonElement> _settings = [];

    public ISettings Settings { get; } = job.Services.GetRequiredService<ISettings>();

    public Guid Actor { get; } = job.Services.GetRequiredService<ICurrentActor>().UserId;

    public (HrmDbContext Db, EmploymentApplier Applier) Open(System.Data.Common.DbConnection connection)
    {
        var db = new HrmDbContext(job.Services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(connection, contextOwnsConnection: false);
        return (db, new EmploymentApplier(db, Settings, PolicyResolver.For(db, job.Services)));
    }

    public (HrmDbContext Db, EmploymentApplier Applier) OpenReader()
    {
        var db = new HrmDbContext(job.Services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        return (db, new EmploymentApplier(db, Settings, PolicyResolver.For(db, job.Services)));
    }

    public async Task<IReadOnlyList<int>> IntListSettingAsync(string key, Guid company, CancellationToken ct) =>
        [.. (await ListSettingAsync(key, company, ct).ConfigureAwait(false)).Select(v => int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0)];

    public async Task<DateOnly> TodayAsync(EmploymentApplier applier, Guid company, CancellationToken ct)
    {
        if (!_todays.TryGetValue(company, out var today))
        {
            _todays[company] = today = await applier.TodayAsync(company, Now, ct).ConfigureAwait(false);
        }

        return today;
    }

    public async Task<JsonElement> SettingAsync(string key, Guid company, CancellationToken ct)
    {
        if (!_settings.TryGetValue((key, company), out var value))
        {
            _settings[(key, company)] = value = (await Settings.GetAsync(key, new SettingContext(company, null), ct).ConfigureAwait(false)).Value.Clone();
        }

        return value;
    }

    public async Task<IReadOnlyList<string>> ListSettingAsync(string key, Guid company, CancellationToken ct)
    {
        var value = await SettingAsync(key, company, ct).ConfigureAwait(false);
        return value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)] : [];
    }

    public async Task<IReadOnlyDictionary<string, DocumentTypeInfo>> TypesAsync(CancellationToken ct)
    {
        var items = await job.Services.GetRequiredService<IOptionListReader>().ItemsAsync(VaultEvents.TypeList, false, ct).ConfigureAwait(false);
        return items.ToDictionary(i => i.Code, i => VaultRules.TypeOf(i.Code, VaultAccess.LabelOf(i.Label), i.Attributes, i.IsActive, Guid.Empty, 0), StringComparer.Ordinal);
    }

    /// <summary>The user of the employee's line manager on the day (R-220: without a link nobody is named).</summary>
    public static async Task<Guid?> ManagerUserAsync(HrmDbContext db, Guid employmentId, DateOnly today, CancellationToken ct)
    {
        var manager = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employmentId && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today))
            .Select(a => a.ManagerEmploymentId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return manager is { } m ? await db.Set<Employment>().AsNoTracking().Where(e => e.Id == m).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false) : null;
    }
}

/// <summary>
/// The daily job <c>hrm.document_expiry_reminders</c> (slice S1.24a Build item 4; FR-HRM-DOC-03): papers of the vault (handed in or verified) and identifiers of persons (S1.20) with an
/// expiry date remind at the days before expiry of their type (the type's <c>reminderDays</c>, else the setting <c>hrm.documents.reminder_days</c>, default 60, 30 and 7), for the
/// employee, the line manager and HR as the setting <c>hrm.documents.expiry_audience</c> says. Each interval goes once for an expiry date (<c>hrm.expiry_reminders</c>); a paper
/// filed late gets the nearest interval only; a renewed paper with a new date reminds again. Only current employments are reminded about. The change log names the job actor.
/// </summary>
internal sealed class DocumentExpiryReminderJob(IClock clock) : IJobHandler
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    public string Code => VaultEvents.ExpiryJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var types = await context.TypesAsync(cancellationToken).ConfigureAwait(false);
        var horizon = DateOnly.FromDateTime(context.Now.UtcDateTime).AddDays(VaultRules.MostReminderLead + 2);
        var (papers, identifiers) = (0, 0);

        Guid? after = null;
        while (true)
        {
            var read = 0;
            var start = after;
            var raised = 0;
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                raised = 0;
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var query = db.Set<EmployeeDocument>().AsNoTracking().Where(d => (d.Status == VaultStatuses.Submitted || d.Status == VaultStatuses.Verified) && d.ExpiryDate != null && d.ExpiryDate <= horizon);
                if (start is { } cursor)
                {
                    query = query.Where(d => d.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(d => d.Id).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                var employmentIds = page.Select(d => d.EmploymentId).Distinct().ToList();
                var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
                var sentFor = await SentAsync(db, "document", page.Select(d => d.Id).ToList(), ct).ConfigureAwait(false);
                foreach (var d in page)
                {
                    after = d.Id;
                    if (!employments.TryGetValue(d.EmploymentId, out var employment) || !CurrentStatuses.Contains(employment.Status))
                    {
                        continue;
                    }

                    var type = VaultAccess.TypeOrDefault(types, d.DocumentType);
                    var label = type.Label.TryGetValue("en", out var en) ? en : type.Code;
                    if (await RemindAsync(context, db, applier, "document", d.Id, d.ExpiryDate!.Value, type.ReminderDays, label, employment, type, sentFor, ct).ConfigureAwait(false))
                    {
                        raised++;
                    }
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            papers += raised;
            if (read < DocumentJobContext.Chunk)
            {
                break;
            }
        }

        after = null;
        while (true)
        {
            var read = 0;
            var start = after;
            var raised = 0;
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                raised = 0;
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var query = db.Set<PersonIdentifier>().AsNoTracking().Where(i => i.ExpiryDate != null && i.ExpiryDate <= horizon);
                if (start is { } cursor)
                {
                    query = query.Where(i => i.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(i => i.Id).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                var personIds = page.Select(i => i.PersonId).Distinct().ToList();
                var current = await db.Set<Employment>().AsNoTracking().Where(e => personIds.Contains(e.PersonId) && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.EmployeeNo).ToListAsync(ct).ConfigureAwait(false);
                var sentFor = await SentAsync(db, "identifier", page.Select(i => i.Id).ToList(), ct).ConfigureAwait(false);
                foreach (var i in page)
                {
                    after = i.Id;
                    var employment = current.Find(e => e.PersonId == i.PersonId);
                    if (employment is not null && await RemindAsync(context, db, applier, "identifier", i.Id, i.ExpiryDate!.Value, null, i.Kind.ToUpperInvariant(), employment, null, sentFor, ct).ConfigureAwait(false))
                    {
                        raised++;
                    }
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            identifiers += raised;
            if (read < DocumentJobContext.Chunk)
            {
                break;
            }
        }

        await job.LogAsync("info", $"{papers} paper and {identifiers} identifier expiry reminders raised.", cancellationToken).ConfigureAwait(false);
        if (await GiveTypesAsync(job, context, cancellationToken).ConfigureAwait(false) is > 0 and var typed)
        {
            await job.LogAsync("info", $"{typed} files of papers handed in earlier were given the type of their paper: the rules of keeping reach them now.", cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Files handed in before a paper's file carried its type (G9, R-3309): each gets the type of its entry, removed entries too, because their files are kept until a rule ends them.</summary>
    private static async Task<int> GiveTypesAsync(IJobExecution job, DocumentJobContext context, CancellationToken cancellationToken)
    {
        var files = job.Services.GetRequiredService<IRecordFiles>();
        var typed = 0;
        Guid? after = null;
        while (true)
        {
            var (start, read, given) = (after, 0, 0);
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                var owners = await files.UntypedAsync(VaultEvents.OwnerType, start, DocumentJobContext.Chunk, transaction, ct).ConfigureAwait(false);
                (read, given) = (owners.Count, 0);
                if (read == 0)
                {
                    return;
                }

                after = owners[^1];
                var (db, _) = context.Open(connection);
                await using var scoped = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var types = await db.Set<EmployeeDocument>().AsNoTracking().Where(d => owners.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.DocumentType, ct).ConfigureAwait(false);
                given = await files.GiveTypesAsync(VaultEvents.OwnerType, types, transaction, ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            typed += given;
            if (read < DocumentJobContext.Chunk)
            {
                return typed;
            }
        }
    }

    /// <summary>The reminders already sent for a page of papers or identifiers, by subject.</summary>
    private static async Task<ILookup<Guid, (DateOnly Expiry, int Days)>> SentAsync(HrmDbContext db, string kind, List<Guid> subjects, CancellationToken ct) =>
        (await db.Set<ExpiryReminder>().AsNoTracking().Where(r => r.SubjectKind == kind && subjects.Contains(r.SubjectId)).Select(r => new { r.SubjectId, r.ExpiryDate, r.DaysBefore }).ToListAsync(ct).ConfigureAwait(false))
        .ToLookup(r => r.SubjectId, r => (r.ExpiryDate, r.DaysBefore));

    /// <summary>Records the intervals now due and raises the reminder of the nearest one; true when a reminder was raised.</summary>
    private static async Task<bool> RemindAsync(DocumentJobContext context, HrmDbContext db, EmploymentApplier applier, string kind, Guid subject, DateOnly expiry, IReadOnlyList<int>? typeDays, string label, Employment employment, DocumentTypeInfo? type,
        ILookup<Guid, (DateOnly Expiry, int Days)> sentFor, CancellationToken ct)
    {
        var today = await context.TodayAsync(applier, employment.CompanyId, ct).ConfigureAwait(false);
        var intervals = typeDays ?? VaultRules.DaysOfSetting(await context.ListSettingAsync("hrm.documents.reminder_days", employment.CompanyId, ct).ConfigureAwait(false), VaultRules.DefaultReminderDays);
        var sent = sentFor[subject].Where(r => r.Expiry == expiry).Select(r => r.Days).ToHashSet();
        var (announce, record) = VaultRules.ReminderDue(intervals, expiry, today, sent);
        if (announce is null)
        {
            return false;
        }

        foreach (var days in record)
        {
            db.Add(new ExpiryReminder
            {
                Id = Guid.CreateVersion7(context.Now),
                CompanyId = employment.CompanyId,
                SubjectKind = kind,
                SubjectId = subject,
                ExpiryDate = expiry,
                DaysBefore = days,
                SentOn = today,
                CreatedAt = context.Now,
                CreatedBy = context.Actor,
            });
        }

        var audience = await context.ListSettingAsync("hrm.documents.expiry_audience", employment.CompanyId, ct).ConfigureAwait(false);
        // A restricted paper is not announced to the line manager and an "HR only" paper not to the employee either: only HR hears of it (S1.24a review M2).
        var manager = audience.Contains("line_manager") && type is not { Restricted: true } and not { HrOnly: true } ? await DocumentJobContext.ManagerUserAsync(db, employment.Id, today, ct).ConfigureAwait(false) : null;
        var employee = audience.Contains("employee") && type is not { HrOnly: true } ? employment.UserRef : null;
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["subject_id"] = subject,
            ["employment_id"] = employment.Id,
            ["company_id"] = employment.CompanyId,
            ["employee_no"] = employment.EmployeeNo,
            ["document_type"] = label,
            ["expiry_date"] = expiry.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ["days_left"] = expiry.DayNumber - today.DayNumber,
            ["employee_user_id"] = employee,
            ["manager_user_id"] = manager,
            ["link"] = kind == "document" ? $"/me/documents?paper={subject}" : $"/people/employees/{employment.Id}",
        };
        var aggregate = kind == "document" ? "hrm.employee_document" : "hrm.person_identifier";
        if (employee is not null || manager is not null)
        {
            applier.RaiseFor(VaultEvents.Expiring, aggregate, subject, context.Now, context.Actor, payload);
        }

        if (audience.Contains("hr"))
        {
            applier.RaiseFor(VaultEvents.ExpiringHr, aggregate, subject, context.Now, context.Actor, payload);
        }

        return true;
    }
}

/// <summary>
/// The daily job <c>hrm.document_requests_due</c> (slice S1.24a Build item 3; FR-HRM-DOC-02): a document request still open (requested, or rejected and not handed in again) after its due
/// date reminds the employee and HR the day after the due date and then every <c>hrm.documents.overdue_repeat_days</c> days. One reminder per request and day.
/// </summary>
internal sealed class DocumentRequestsDueJob(IClock clock) : IJobHandler
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    public string Code => VaultEvents.OverdueJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var context = new DocumentJobContext(job, clock);
        var types = await context.TypesAsync(cancellationToken).ConfigureAwait(false);
        var horizon = DateOnly.FromDateTime(context.Now.UtcDateTime).AddDays(1);
        var total = 0;
        Guid? after = null;
        while (true)
        {
            var read = 0;
            var start = after;
            var raised = 0;
            await job.CommitChunkAsync(async (connection, transaction, ct) =>
            {
                raised = 0;
                var (db, applier) = context.Open(connection);
                await using var _ = db;
                await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
                var query = db.Set<EmployeeDocument>().AsNoTracking().Where(d => (d.Status == VaultStatuses.Requested || d.Status == VaultStatuses.Rejected) && d.RequestedBy != null && d.RequestedDueDate != null && d.RequestedDueDate < horizon);
                if (start is { } cursor)
                {
                    query = query.Where(d => d.Id.CompareTo(cursor) > 0);
                }

                var page = await query.OrderBy(d => d.Id).Take(DocumentJobContext.Chunk).ToListAsync(ct).ConfigureAwait(false);
                read = page.Count;
                var employmentIds = page.Select(d => d.EmploymentId).Distinct().ToList();
                var employments = await db.Set<Employment>().AsNoTracking().Where(e => employmentIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct).ConfigureAwait(false);
                foreach (var d in page)
                {
                    after = d.Id;
                    if (!employments.TryGetValue(d.EmploymentId, out var employment) || !CurrentStatuses.Contains(employment.Status))
                    {
                        continue;
                    }

                    var today = await context.TodayAsync(applier, d.CompanyId, ct).ConfigureAwait(false);
                    var repeatSetting = await context.SettingAsync("hrm.documents.overdue_repeat_days", d.CompanyId, ct).ConfigureAwait(false);
                    var repeat = repeatSetting.ValueKind == JsonValueKind.Number ? repeatSetting.GetInt32() : 7;
                    var due = d.RequestedDueDate!.Value;
                    if (!VaultRules.OverdueReminderToday(due, today, repeat))
                    {
                        continue;
                    }

                    var todayText = today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                    var already = await db.Database.SqlQuery<bool>($"select exists (select 1 from hrm.outbox_messages where event_type = {VaultEvents.Overdue} and aggregate_id = {d.Id} and payload->>'reminder_on' = {todayText}) as \"Value\"").SingleAsync(ct).ConfigureAwait(false);
                    if (already)
                    {
                        continue;
                    }

                    var type = VaultAccess.TypeOrDefault(types, d.DocumentType);
                    var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["document_id"] = d.Id,
                        ["employment_id"] = employment.Id,
                        ["company_id"] = d.CompanyId,
                        ["employee_no"] = employment.EmployeeNo,
                        ["employee_user_id"] = employment.UserRef,
                        ["document_type"] = type.Label.TryGetValue("en", out var en) ? en : type.Code,
                        ["due_date"] = due.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                        ["days_late"] = today.DayNumber - due.DayNumber,
                        ["reminder_on"] = todayText,
                        ["link"] = $"/me/documents?paper={d.Id}",
                    };
                    applier.RaiseFor(VaultEvents.Overdue, "hrm.employee_document", d.Id, context.Now, context.Actor, payload);
                    applier.RaiseFor(VaultEvents.OverdueHr, "hrm.employee_document", d.Id, context.Now, context.Actor, payload);
                    raised++;
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }, null, null, cancellationToken).ConfigureAwait(false);
            total += raised;
            if (read < DocumentJobContext.Chunk)
            {
                break;
            }
        }

        await job.LogAsync("info", $"{total} overdue document request reminders raised.", cancellationToken).ConfigureAwait(false);
    }
}
