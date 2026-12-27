using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>
/// Applies an approved erasure or retention run (slice S1.53a Build items 3 and 4), for the endpoint and for the job <c>hrm.retention_purge</c>. For each subject of the
/// stored plan the plan is worked out again on the day (a legal hold, a new employment or a changed period since the approval stops what is no longer allowed) and only
/// what is still allowed is applied; the request keeps, per subject, what each category changed and what was refused now with the reason. Every source step is
/// idempotent, so a run that stopped half way is completed by the next.
/// </summary>
internal sealed class PrivacyCompletion(HrmDbContext db, IClock clock, PrivacyPlanner planner, EmploymentApplier applier)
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
        var progress = ErasureProgress.Read(request.Outcome); // what an earlier run did before it stopped (S1.93, R-2847)
        var reason = $"{request.RequestNo}: {request.Reason}";
        foreach (var planned in request.Plan.RootElement.GetProperty("subjects").EnumerateArray())
        {
            var personId = planned.GetProperty("personId").GetGuid();
            var allowedThen = planned.TryGetProperty("items", out var items)
                ? items.EnumerateArray().Where(i => i.GetProperty("outcome").GetString() == PrivacyRules.Allowed).Select(i => i.GetProperty("category").GetString()!).ToList()
                : [];
            var outcome = new JsonObject { ["personId"] = personId };
            var subject = await planner.SubjectAsync(personId, actorId, ct).ConfigureAwait(false);
            if (subject?.Latest is not { } latest || allowedThen.Count == 0)
            {
                outcome["done"] = JsonSerializer.SerializeToNode(progress.DoneFor(personId), JsonSerializerOptions.Web);
                subjects.Add(outcome);
                continue;
            }

            var today = await applier.TodayAsync(latest.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
            var now = await planner.PlanAsync(subject, allowedThen, latest.CompanyId, today, ct).ConfigureAwait(false);
            var allowed = PrivacyRules.AllowedCategories(now).Where(allowedThen.Contains).ToList();
            await planner.ApplyAsync(subject, allowed, reason, category =>
            {
                progress.Start(personId, category);
                return SaveAsync(requestId, actorId, progress, ct);
            }, step =>
            {
                progress.Finish(personId, step);
                return SaveAsync(requestId, actorId, progress, ct);
            }, ct).ConfigureAwait(false);
            outcome["done"] = JsonSerializer.SerializeToNode(progress.DoneFor(personId), JsonSerializerOptions.Web);
            if (progress.InterruptedFor(personId) is { Count: > 0 } interrupted)
            {
                outcome["interrupted"] = JsonSerializer.SerializeToNode(interrupted, JsonSerializerOptions.Web);
            }

            outcome["refused"] = JsonSerializer.SerializeToNode(now.Where(i => i.Outcome == PrivacyRules.Refused).ToList(), JsonSerializerOptions.Web);
            subjects.Add(outcome);
        }

        db.ChangeTracker.Clear();
        var row = await db.Set<PrivacyRequest>().FirstAsync(r => r.Id == requestId, ct).ConfigureAwait(false);
        if (row.Status != PrivacyRules.Approved)
        {
            return null; // completed by another run meanwhile: what it did is on the request
        }

        var stamp = clock.UtcNow;
        var result = new JsonObject { ["subjects"] = subjects };
        row.Status = PrivacyRules.Completed;
        row.CompletedAt = stamp;
        row.Outcome = JsonDocument.Parse(result.ToJsonString());
        EmploymentApplier.Bump(row, stamp, actorId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new { id = row.Id, status = row.Status, outcome = result };
    }

    /// <summary>Puts the progress on the request while it is approved, in a transaction of its own: the steps commit on their own too.</summary>
    private async Task SaveAsync(Guid requestId, Guid actorId, ErasureProgress progress, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var row = await db.Set<PrivacyRequest>().FirstAsync(r => r.Id == requestId, ct).ConfigureAwait(false);
        row.Outcome = JsonDocument.Parse(progress.ToJson().ToJsonString());
        EmploymentApplier.Bump(row, clock.UtcNow, actorId);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
    }
}
