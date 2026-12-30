using System.Data.Common;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>What a held change of the main employment carries: the employment to make main, its company and person, and the one that was main when it was asked for.</summary>
internal sealed record PrimaryPlan(Guid EmploymentId, Guid CompanyId, Guid PersonId, Guid? FromEmploymentId);

/// <summary>
/// The shared steps of choosing a person's main employment (slice S1.73a instalment 2; FR-HRM-EMP-13, R-956): the person's current employments with their rows locked, the checks
/// of <see cref="ConcurrencyRules"/>, and the move (the old main employment first, then the new one: the database allows one current main employment per person).
/// </summary>
internal static class PrimaryChanger
{
    public const string Kind = "hrm.employment.primary_change";
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    /// <summary>The person's current employments, locked in id order for the rest of the transaction when <paramref name="lockRows"/> is set.</summary>
    public static async Task<List<Employment>> CurrentAsync(HrmDbContext db, Guid personId, bool lockRows, CancellationToken ct)
    {
        if (lockRows)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where person_id = {personId} and status in ('pre_joining', 'active', 'on_notice') order by id for update", ct).ConfigureAwait(false);
        }

        return await db.Set<Employment>().Where(e => e.PersonId == personId && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
    }

    public static string? Check(Employment target, IReadOnlyList<Employment> current) =>
        ConcurrencyRules.CheckPrimaryChange(Of(target), [.. current.Select(Of)]);

    /// <summary>Moves the main employment to <paramref name="target"/> (the rows are tracked and the caller has checked them); returns the one that was main, or null.</summary>
    public static async Task<Employment?> MoveAsync(HrmDbContext db, Employment target, IReadOnlyList<Employment> current, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        var old = current.FirstOrDefault(e => e.IsPrimary && e.Id != target.Id);
        if (old is not null)
        {
            old.IsPrimary = false;
            EmploymentApplier.Bump(old, now, actor);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        target.IsPrimary = true;
        EmploymentApplier.Bump(target, now, actor);
        db.Add(new OutboxMessage
        {
            Id = Guid.CreateVersion7(now),
            OccurredAt = now,
            EventType = EmploymentEvents.PrimaryChanged,
            AggregateType = EmploymentEvents.AggregateType,
            AggregateId = target.Id,
            Payload = JsonSerializer.SerializeToDocument(new { employmentId = target.Id, personId = target.PersonId, companyId = target.CompanyId, fromEmploymentId = old?.Id }, JsonSerializerOptions.Web),
            Headers = JsonSerializer.SerializeToDocument(new { actor }, JsonSerializerOptions.Web),
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return old;
    }

    private static CurrentEmployment Of(Employment e) => new(e.Id, e.CompanyId, e.EmployeeType, e.IsPrimary);
}

/// <summary>
/// Choosing which of a person's current employments is the main one (slice S1.73a instalment 2; FR-HRM-EMP-13, R-956, FR-XM-32): while <c>hrm.employments.primary_requires_approval</c>
/// is on (the default) the change is held for a second person who holds <c>hrm.employments.primary_approve</c>; the requester can never approve it. Nothing is combined across
/// employments, only the flag moves.
/// </summary>
internal sealed class EmploymentPrimaryService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IHeldChanges held) : IEmploymentPrimaryService
{
    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ChangeAsync(Guid employmentId, PrimaryChangeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(EmploymentPermissions.PrimaryChange, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = request.Reason?.Trim();
        if (reason is { Length: > 500 })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [PersonService.TooLong] });
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, cancellationToken).ConfigureAwait(false);
        if (employment is null || !await scope.AllowsActionAsync(employment, EmploymentAccess.Scope, EmploymentPermissions.PrimaryChange, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await scope.AllowsAsync(employment, EmploymentAccess.Scope, "primary_change", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var approval = (await settings.GetAsync(HrmSettingKeys.HrmEmploymentsPrimaryRequiresApproval, new SettingContext(employment.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value;
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await PrimaryChanger.CurrentAsync(db, employment.PersonId, lockRows: true, cancellationToken).ConfigureAwait(false);
            var target = current.FirstOrDefault(e => e.Id == employmentId);
            if (target is null)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return PeopleResult.Conflict(EmploymentService.NotCurrent);
            }

            if (request.RowVersion is not null && target.RowVersion != request.RowVersion)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return PeopleResult.Conflict(PersonService.Concurrency);
            }

            if (PrimaryChanger.Check(target, current) is { } refused)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return PeopleResult.Conflict(refused);
            }

            // One's own always waits for somebody else (X3, R-3348).
            if (approval.ValueKind != JsonValueKind.False || await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
            {
                var plan = new PrimaryPlan(employmentId, employment.CompanyId, employment.PersonId, current.FirstOrDefault(e => e.IsPrimary)?.Id);
                var requestId = await held.SubmitAsync(new HeldChangeRequest(PrimaryChanger.Kind, EmploymentAccess.Scope.Resource, employmentId, JsonSerializer.Serialize(plan, JsonSerializerOptions.Web), string.IsNullOrEmpty(reason) ? null : reason),
                    tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new PeopleResult(PeopleOutcome.Pending, Body: new { status = "pending", requestId });
            }

            var old = await PrimaryChanger.MoveAsync(db, target, current, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: new { status = "applied", employmentId, fromEmploymentId = old?.Id });
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }
}

/// <summary>
/// Applies a held change of the main employment when a second person approves it (FR-HRM-EMP-13, FR-XM-32: the kernel refuses the requester). The approver needs
/// <c>hrm.employments.primary_approve</c> and both employments inside their data scope; nobody approves a change of their own employments. Everything is checked again on the
/// approval's transaction: the target is still a current, not-main employment of the person.
/// </summary>
internal sealed class PrimaryChangeHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor) : IHeldChangeHandler
{
    public const string OwnEmployment = "errors.hrm.employment.primary_own";

    public string Kind => PrimaryChanger.Kind;

    public string ApprovePermission => EmploymentPermissions.PrimaryApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return false;
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        var source = new DbContextScopeSource(db);
        var probe = new Employment { CompanyId = plan.CompanyId, Id = plan.EmploymentId, EmployeeNo = string.Empty, EmployeeType = string.Empty, Status = string.Empty };
        return await scope.AllowsAsync(probe, EmploymentAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(probe, EmploymentAccess.Scope, "primary_approve", source, cancellationToken).ConfigureAwait(false);
    }

    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) => RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        var current = await PrimaryChanger.CurrentAsync(db, plan.PersonId, lockRows: apply, cancellationToken).ConfigureAwait(false);
        var target = current.FirstOrDefault(e => e.Id == plan.EmploymentId);
        if (target is null)
        {
            return new HeldChangeProblem(EmploymentService.NotCurrent);
        }

        // Nobody approves a change of their own employments (FR-XM-32, as for pay accounts: the employee never approves).
        if ((await Access.OwnRows.UsersOfAsync(db, plan.PersonId, cancellationToken).ConfigureAwait(false)).Contains(actor.UserId))
        {
            return new HeldChangeProblem(OwnEmployment, Forbidden: true);
        }

        var source = new DbContextScopeSource(db);
        foreach (var e in current)
        {
            if (!await scope.AllowsAsync(e, EmploymentAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false))
            {
                return new HeldChangeProblem("errors.access.forbidden", Forbidden: true);
            }
        }

        if (PrimaryChanger.Check(target, current) is { } refused)
        {
            return new HeldChangeProblem(refused);
        }

        if (!apply)
        {
            return null;
        }

        await PrimaryChanger.MoveAsync(db, target, current, clock.UtcNow, actor.UserId, cancellationToken).ConfigureAwait(false);
        return null;
    }

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        var ids = new List<Guid> { plan.EmploymentId };
        if (plan.FromEmploymentId is { } from)
        {
            ids.Add(from);
        }

        var rows = await (from e in db.Set<Employment>().AsNoTracking()
                          join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                          where ids.Contains(e.Id)
                          select new { e.Id, e.EmployeeNo, e.CompanyId, Person = p }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var to = rows.FirstOrDefault(r => r.Id == plan.EmploymentId);
        var subject = to is null ? null : new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = $"{to.EmployeeNo} {PersonService.DisplayName(to.Person)}",
            ["ur"] = $"{to.EmployeeNo} {to.Person.NameLocal ?? PersonService.DisplayName(to.Person)}",
        };
        var details = new List<HeldChangeDetail>();
        if (to is not null)
        {
            details.Add(new HeldChangeDetail("hrm.primary.detail.new_main", "text", Text: to.EmployeeNo));
        }

        if (rows.FirstOrDefault(r => r.Id == plan.FromEmploymentId) is { } old)
        {
            details.Add(new HeldChangeDetail("hrm.primary.detail.old_main", "text", Text: old.EmployeeNo));
        }

        return new HeldChangeDescription(subject, details);
    }

    private async Task<HrmDbContext> OnAsync(DbTransaction transaction, CancellationToken ct)
    {
        var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        return db;
    }

    private static PrimaryPlan? Read(HeldChange change)
    {
        try
        {
            return JsonSerializer.Deserialize<PrimaryPlan>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
