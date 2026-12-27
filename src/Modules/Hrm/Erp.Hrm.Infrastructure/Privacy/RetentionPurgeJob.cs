using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Contracts.Privacy;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Audit;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Numbering;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>
/// The daily job <c>hrm.retention_purge</c> (slice S1.53a Build item 4; FR-HRM-PRV-04, GHR-05, KRN-DOC-04). In order:
/// <list type="number">
/// <item>destroys the files of every privacy export past its expiry day (the vault entry is marked removed, the request expired);</item>
/// <item>applies every approved erasure and retention run not yet completed (worked out again on the day, <see cref="PrivacyCompletion"/>);</item>
/// <item>for each company whose setting <c>hrm.privacy.retention.mode</c> is not <c>off</c>, finds the former employees (no current employment) for whom a retention
/// period has passed for data they still hold, at most <see cref="Batch"/> per company and run, in an order that changes every day; with <c>approval</c> (the default) it raises one retention run per company for the
/// approval route <c>hrm.erasure_approval</c>; with <c>automatic</c> it applies them at once and records a completed run.</item>
/// </list>
/// A person in a waiting request is left for that request; a person on legal hold, still employed or with a period not set is never due (<see cref="PrivacyRules"/>).
/// Each run's work is in the job log, on the privacy requests and in the change log. No period has a default: nothing is found until the customer sets one (AS-4).
/// </summary>
internal sealed class RetentionPurgeJob(IClock clock) : IJobHandler
{
    /// <summary>The most people planned per company and run (a property so a test can make the batch small; review S1.53a finding 3).</summary>
    internal static int Batch { get; set; } = 200;
    public const string ModeOff = "off";
    public const string ModeApproval = "approval";
    public const string ModeAutomatic = "automatic";

    public string Code => PrivacyFlows.PurgeJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var ct = cancellationToken;
        var services = job.Services;
        var db = services.GetRequiredService<HrmDbContext>();
        var applier = services.GetRequiredService<EmploymentApplier>();
        var planner = services.GetRequiredService<PrivacyPlanner>();
        var files = services.GetRequiredService<IPersonalFiles>();
        var actor = services.GetRequiredService<ICurrentActor>().UserId;

        var expired = await ExpireExportsAsync(db, applier, files, actor, ct).ConfigureAwait(false);
        var completion = new PrivacyCompletion(db, clock, planner, applier, services.GetRequiredService<IAuditEvents>());
        var approved = await db.Set<PrivacyRequest>().AsNoTracking().Where(r => r.Status == PrivacyRules.Approved && r.Kind != PrivacyRules.KindAccess).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync(ct).ConfigureAwait(false);
        var applied = 0;
        var failures = new List<string>();

        // Each request and each company on its own (review S1.53a finding 6): one that fails is logged by its number and the rest still run; the run fails at the end.
        foreach (var id in approved)
        {
            try
            {
                await using var held = await PrivacyCompletion.LockAsync(db, id, ct).ConfigureAwait(false);
                if (held is not null)
                {
                    applied += await completion.ApplyAsync(id, actor, ct).ConfigureAwait(false) is null ? 0 : 1;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
                var number = await db.Set<PrivacyRequest>().AsNoTracking().Where(r => r.Id == id).Select(r => r.RequestNo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
                failures.Add($"request {number ?? id.ToString()}: {e.GetType().Name}");
            }
        }

        var (raised, automatic, persons) = (0, 0, 0);
        var companies = await db.Set<Employment>().AsNoTracking().Select(e => e.CompanyId).Distinct().OrderBy(c => c).ToListAsync(ct).ConfigureAwait(false);
        foreach (var company in companies)
        {
            try
            {
                var (r, a, p) = await ScanAsync(services, db, applier, planner, company, actor, ct).ConfigureAwait(false);
                (raised, automatic, persons) = (raised + r, automatic + a, persons + p);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
                failures.Add($"company {company}: {e.GetType().Name}");
            }
        }

        await job.LogAsync("info", string.Create(CultureInfo.InvariantCulture,
            $"{expired} expired privacy exports destroyed, {applied} approved erasures applied, {raised} retention runs raised for approval and {automatic} applied automatically, covering {persons} people."), ct).ConfigureAwait(false);
        if (failures.Count > 0)
        {
            await job.LogAsync("error", "Not done: " + string.Join("; ", failures), ct).ConfigureAwait(false);
            throw new InvalidOperationException($"{failures.Count} privacy items failed; the rest was done (see the run log).");
        }
    }

    private async Task<int> ExpireExportsAsync(HrmDbContext db, EmploymentApplier applier, IPersonalFiles files, Guid actor, CancellationToken ct)
    {
        var count = 0;
        var latest = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(1); // no company's date is later; each request is then checked against its company's own date
        var due = await db.Set<PrivacyRequest>().AsNoTracking().Where(r => r.Kind == PrivacyRules.KindAccess && r.Status == PrivacyRules.Completed && r.ExpiresOn != null && r.ExpiresOn < latest)
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var request in due)
        {
            var today = await applier.TodayAsync(request.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
            if (request.ExpiresOn >= today)
            {
                continue;
            }

            {
                // The summary sits on the vault entry, the full copy on the request (review S1.53a finding 1).
                Guid[] owners = request.DocumentId is { } entryId ? [entryId, request.Id] : [request.Id];
                var stored = await files.ListAsync(owners, [], ct).ConfigureAwait(false);
                await files.DestroyAsync([.. stored.Select(f => f.Id)], $"{request.RequestNo}: the copy expired", actor, ct).ConfigureAwait(false);
            }

            db.ChangeTracker.Clear();
            var now = clock.UtcNow;
            var row = await db.Set<PrivacyRequest>().FirstAsync(r => r.Id == request.Id, ct).ConfigureAwait(false);
            row.Status = PrivacyRules.Expired;
            EmploymentApplier.Bump(row, now, actor);
            if (request.DocumentId is { } id && await db.Set<EmployeeDocument>().FirstOrDefaultAsync(d => d.Id == id, ct).ConfigureAwait(false) is { } entry)
            {
                entry.Status = "removed";
                EmploymentApplier.Bump(entry, now, actor);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            count++;
        }

        db.ChangeTracker.Clear();
        return count;
    }

    /// <summary>One company's retention scan; answers the runs raised for approval, the runs applied and the people covered.</summary>
    private async Task<(int Raised, int Automatic, int Persons)> ScanAsync(IServiceProvider services, HrmDbContext db, EmploymentApplier applier, PrivacyPlanner planner, Guid company, Guid actor, CancellationToken ct)
    {
        var settings = services.GetRequiredService<ISettings>();
        var modeValue = (await settings.GetAsync("hrm.privacy.retention.mode", new SettingContext(company, null), ct).ConfigureAwait(false)).Value;
        var mode = modeValue.ValueKind == JsonValueKind.String ? modeValue.GetString() : ModeApproval;
        if (mode == ModeOff)
        {
            return (0, 0, 0);
        }

        var periods = await planner.PeriodsAsync(company, ct).ConfigureAwait(false);
        var shortest = periods.Values.Where(p => p.Months > 0).Select(p => p.Months).DefaultIfEmpty(0).Min();
        if (shortest == 0)
        {
            return (0, 0, 0); // no period is set: nothing is ever due (AS-4)
        }

        var today = await applier.TodayAsync(company, clock.UtcNow, ct).ConfigureAwait(false);
        // Only people for whom a period has passed for data they still hold (review S1.53a finding 3): each erasable category's end, and the identity's end, which waits
        // for every category whose records must stay attributable. A category without a period has no end (DateOnly.MinValue: nobody ended before it). The order
        // rotates each day, so people held back (a legal hold, a user who can still sign in) never keep the others out of the batch for good.
        DateOnly Before(params string[] keys)
        {
            var months = keys.Select(k => PrivacyRules.PeriodOf(k, periods).Months).ToList();
            return months.TrueForAll(m => m is not null) ? today.AddMonths(-months.Max(m => m!.Value)) : DateOnly.MinValue;
        }

        var contact = Before(HrmPersonalData.Contact);
        var family = Before(HrmPersonalData.Family);
        var qualifications = Before(HrmPersonalData.Qualifications);
        var documents = Before(HrmPersonalData.Documents);
        var requests = Before(HrmPersonalData.Requests);
        var identity = Before(PrivacyRules.Identity, HrmPersonalData.EmploymentRecords, HrmPersonalData.Time, HrmPersonalData.Payroll);
        var rotation = PrivacyService.Day(today);
        var candidates = await db.Database.SqlQuery<Guid>($"""
            with ended as (
                select e.person_id,
                       max(coalesce(e.separation_date, e.joining_date)) as ended,
                       (array_agg(e.company_id order by e.joining_date desc, e.id desc))[1] as company_id,
                       array_agg(e.id) as employments
                from hrm.employments e
                group by e.person_id
                having bool_and(e.status in ('separated', 'cancelled')))
            select x.person_id as "Value"
            from ended x join hrm.persons p on p.id = x.person_id
            where x.company_id = {company} and p.anonymised_at is null
              and (
                   (x.ended < {contact} and (exists (select 1 from hrm.person_contacts c where c.person_id = x.person_id)
                                              or exists (select 1 from hrm.person_addresses a where a.person_id = x.person_id)))
                or (x.ended < {family} and exists (select 1 from hrm.person_relations r where r.person_id = x.person_id and r.full_name <> 'Erased'))
                or (x.ended < {qualifications} and exists (select 1 from hrm.person_qualifications q where q.person_id = x.person_id))
                or (x.ended < {documents} and exists (select 1 from hrm.employee_documents d where d.employment_id = any(x.employments) and d.status <> 'removed'))
                or (x.ended < {requests} and (exists (select 1 from hrm.change_requests cr where cr.employment_id = any(x.employments) and not (cr.proposed ? 'erased'))
                                              or exists (select 1 from hrm.service_requests sr where sr.employment_id = any(x.employments) and not (sr.details ? 'erased'))))
                or x.ended < {identity})
              and x.person_id not in (
                  select (s ->> 'personId')::uuid from hrm.privacy_requests r cross join lateral jsonb_array_elements(r.plan -> 'subjects') s
                  where r.status in ('submitted', 'approved') and r.kind in ('erasure', 'retention'))
            order by md5(x.person_id::text || {rotation})
            limit {Batch}
            """).ToListAsync(ct).ConfigureAwait(false);
        var due = new List<(PrivacySubject Subject, IReadOnlyList<PrivacyRules.PlanItem> Items)>();
        foreach (var personId in candidates)
        {
            var subject = await planner.SubjectAsync(personId, actor, ct).ConfigureAwait(false);
            if (subject is null)
            {
                continue;
            }

            var items = await planner.PlanAsync(subject, [], company, today, ct).ConfigureAwait(false);
            if (PrivacyRules.AllowedCategories(items).Count > 0)
            {
                due.Add((subject, items));
            }
        }

        if (due.Count == 0)
        {
            return (0, 0, 0);
        }

        var subjects = new JsonArray();
        foreach (var (subject, items) in due)
        {
            subjects.Add(PrivacyService.PlanJson(subject, items, null)["subjects"]![0]!.DeepClone());
        }

        var plan = new JsonObject { ["subjects"] = subjects };
        var now = clock.UtcNow;
        var row = new PrivacyRequest
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, Kind = PrivacyRules.KindRetention, ReceivedOn = today,
            Reason = $"Retention run of {PrivacyService.Day(today)}", Categories = [], Plan = JsonDocument.Parse(plan.ToJsonString()),
            Status = mode == ModeAutomatic ? PrivacyRules.Approved : PrivacyRules.Submitted,
            CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor, RowVersion = 1,
        };
        var numbers = services.GetRequiredService<INumberAllocator>();
        var workflow = services.GetRequiredService<IWorkflowService>();
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var transaction = tx.GetDbTransaction();
            row.RequestNo = await numbers.AssignAsync(new NumberRequest(PrivacyService.NumberType, company, null, today), transaction, ct).ConfigureAwait(false);
            db.Add(row);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (mode != ModeAutomatic)
            {
                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["company"] = JsonSerializer.SerializeToElement(company.ToString()),
                    ["request_no"] = JsonSerializer.SerializeToElement(row.RequestNo),
                    ["kind"] = JsonSerializer.SerializeToElement(PrivacyRules.KindRetention),
                    ["reason"] = JsonSerializer.SerializeToElement(row.Reason),
                };
                var subjectUsers = due.SelectMany(d => d.Subject.Subject.UserIds).Distinct().ToList();
                var started = await workflow.StartAsync(new WorkflowStartRequest(PrivacyFlows.Erasure, row.Id, company, subjectUsers, values), transaction, ct).ConfigureAwait(false);
                row.WorkflowInstanceId = started.InstanceId;
                EmploymentApplier.Bump(row, now, actor);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (mode == ModeAutomatic)
        {
            await new PrivacyCompletion(db, clock, planner, applier, services.GetRequiredService<IAuditEvents>()).ApplyAsync(row.Id, actor, ct).ConfigureAwait(false);
            return (0, 1, due.Count);
        }

        return (1, 0, due.Count);
    }
}
