using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>
/// Applies an approved erasure or retention run (slice S1.53a Build items 3 and 4), for the endpoint and for the job <c>hrm.retention_purge</c>. For each subject of the
/// stored plan the plan is worked out again on the day (a legal hold, a new employment or a changed period since the approval stops what is no longer allowed) and only
/// what is still allowed is applied; the request keeps, per subject, what each category changed and what was refused now with the reason. Every source step is
/// idempotent, so a run that stopped half way is completed by the next.
/// </summary>
internal sealed class PrivacyCompletion(HrmDbContext db, IClock clock, PrivacyPlanner planner, EmploymentApplier applier, IAuditEvents audit)
{
    /// <summary>
    /// Holds a request while it is completed (review S1.53a finding 6): a session advisory lock on the HR context's connection, kept open until disposed, so the endpoint and
    /// the nightly job never apply one request at the same time. Null when someone else holds it.
    /// </summary>
    public static async Task<IAsyncDisposable?> LockAsync(HrmDbContext db, Guid requestId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var key = "hrm.privacy_request:" + requestId.ToString("N");
        var taken = await db.Database.SqlQuery<bool>($"select pg_try_advisory_lock(hashtextextended({key}, 0)) as \"Value\"").SingleAsync(ct).ConfigureAwait(false);
        if (!taken)
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            return null;
        }

        return new Held(db, key);
    }

    private sealed class Held(HrmDbContext db, string key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await db.Database.SqlQuery<bool>($"select pg_advisory_unlock(hashtextextended({key}, 0)) as \"Value\"").SingleAsync().ConfigureAwait(false);
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Applies the request; answers the outcome, or null when the request is not (or no longer) approved.</summary>
    public async Task<object?> ApplyAsync(Guid requestId, Guid actorId, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var request = await db.Set<PrivacyRequest>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == requestId, ct).ConfigureAwait(false);
        if (request is null || request.Status != PrivacyRules.Approved || request.Kind == PrivacyRules.KindAccess)
        {
            return null;
        }

        var subjects = new JsonArray();
        var unsaved = new List<JsonObject>(); // the results of people that no save carries yet
        var progress = ErasureProgress.Read(request.Outcome); // what an earlier run did before it stopped (S1.93, R-2847)
        var reason = $"{request.RequestNo}: {request.Reason}";
        void Result(JsonObject outcome)
        {
            subjects.Add(outcome);
            unsaved.Add(outcome);
        }

        foreach (var planned in request.Plan.RootElement.GetProperty("subjects").EnumerateArray())
        {
            var personId = planned.GetProperty("personId").GetGuid();
            var allowedThen = planned.TryGetProperty("items", out var items)
                ? items.EnumerateArray().Where(i => i.GetProperty("outcome").GetString() == PrivacyRules.Allowed).Select(i => i.GetProperty("category").GetString()!).ToList()
                : [];
            var subject = await planner.SubjectAsync(personId, actorId, ct).ConfigureAwait(false);
            if (subject?.Latest is not { } latest || allowedThen.Count == 0)
            {
                Result(progress.ResultFor(personId));
                continue;
            }

            var today = await applier.TodayAsync(latest.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
            var now = await planner.PlanAsync(subject, allowedThen, latest.CompanyId, today, ct).ConfigureAwait(false);
            var allowed = PrivacyRules.AllowedCategories(now).Where(allowedThen.Contains).ToList();
            if (allowed.Count > 0)
            {
                // One save per person, before the first step: it carries the results of the people before and what is about to be done for this one (R-2858).
                progress.Start(personId, allowed);
                await SaveAsync(request, actorId, progress, personId, unsaved, ct).ConfigureAwait(false);
                unsaved.Clear();
                try
                {
                    await planner.ApplyAsync(subject, allowed, reason, category =>
                    {
                        db.ChangeTracker.Clear(); // every step reads what the one before left
                        progress.Begin(personId, category);
                    }, step => progress.Finish(personId, step), ct).ConfigureAwait(false);
                }
                catch
                {
                    progress.Stop(personId);
                    await StoppedAsync(request, actorId, progress, personId).ConfigureAwait(false);
                    throw;
                }

                progress.End(personId);
                db.ChangeTracker.Clear();
            }

            var outcome = progress.ResultFor(personId);
            outcome["refused"] = JsonSerializer.SerializeToNode(now.Where(i => i.Outcome == PrivacyRules.Refused).ToList(), JsonSerializerOptions.Web);
            Result(outcome);
        }

        var result = new JsonObject { ["subjects"] = subjects };
        object? answer = null;
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var row = await db.Set<PrivacyRequest>().FirstAsync(r => r.Id == requestId, ct).ConfigureAwait(false);
            if (row.Status != PrivacyRules.Approved)
            {
                return; // completed by another run meanwhile: what it did is on the request
            }

            await LogAsync(request, unsaved, tx, ct).ConfigureAwait(false);
            var stamp = clock.UtcNow;
            row.Status = PrivacyRules.Completed;
            row.CompletedAt = stamp;
            row.Outcome = JsonDocument.Parse(result.ToJsonString());
            EmploymentApplier.Bump(row, stamp, actorId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            answer = new { id = row.Id, status = row.Status, outcome = result };
        }).ConfigureAwait(false);
        return answer;
    }

    /// <summary>
    /// Puts the entries of the people finished since the last save and of the one who is next on the request, in a transaction of its own (the steps commit on their own too). The row is written without the
    /// change log's before and after, which would repeat everybody each time; the change log gets one entry for the result of each finished person (R-2858).
    /// </summary>
    private Task SaveAsync(PrivacyRequest request, Guid actorId, ErasureProgress progress, Guid next, List<JsonObject> finished, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            var entries = progress.Entries([.. finished.Select(f => f["personId"]!.GetValue<Guid>()), next]).ToJsonString();
            var now = clock.UtcNow;
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                update hrm.privacy_requests
                set outcome = jsonb_build_object('progress', coalesce(outcome -> 'progress', jsonb_build_object()) || {entries}::jsonb), updated_at = {now}, updated_by = {actorId}, row_version = row_version + 1
                where id = {request.Id} and status = {PrivacyRules.Approved}
                """, ct).ConfigureAwait(false);
            await LogAsync(request, finished, tx, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        });

    /// <summary>A step failed: what was done before it and which one was under way. When this cannot be written either, the entry made before the first step stands and names them all.</summary>
    private async Task StoppedAsync(PrivacyRequest request, Guid actorId, ErasureProgress progress, Guid person)
    {
        try
        {
            await SaveAsync(request, actorId, progress, person, [], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is DbException or DbUpdateException or InvalidOperationException)
        {
            db.ChangeTracker.Clear();
        }
    }

    private async Task LogAsync(PrivacyRequest request, List<JsonObject> results, IDbContextTransaction tx, CancellationToken ct)
    {
        foreach (var result in results)
        {
            await audit.RecordChangeAsync("hrm.privacy_requests", request.Id, request.CompanyId, "outcome", result, tx.GetDbTransaction(), ct).ConfigureAwait(false);
        }
    }
}
