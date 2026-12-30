using System.Data.Common;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Employments;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// Applies a held change of payment accounts when a second person approves it (FR-HRM-EMP-06, FR-KRN-IAM-14, FR-XM-32: the kernel
/// refuses the requester). The approver needs <c>hrm.employee_bank_accounts.approve</c> and the employment's accounts inside their data
/// scope (read and update). Everything is checked again on the approval's transaction: the employment is still current, no account
/// changed since the request (else the request is void: "changed meanwhile"), and the split rule holds on every date.
/// </summary>
internal class BankAccountChangeHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, IFieldAccess fields) : IHeldChangeHandler
{
    public const string OwnAccount = "errors.hrm.bank_account.own_account";

    /// <summary>The sign-in that asked is no longer the employee's, or was ended (R-3711).</summary>
    public const string SignInEnded = "errors.hrm.bank_account.own_sign_in_ended";

    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    public virtual string Kind => BankAccountPlanner.Kind;

    /// <summary>Whether the employee asked for it themselves (<see cref="OwnBankAccountRequestHandler"/>).</summary>
    protected virtual bool Own => false;

    public string ApprovePermission => EmploymentPermissions.BankAccountsApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (BankPlan.Read(change.Payload) is not { } plan)
        {
            return false;
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        var source = new DbContextScopeSource(db);
        var probe = new EmployeeBankAccount { CompanyId = plan.CompanyId, EmploymentId = plan.EmploymentId, PaymentMode = string.Empty, SplitKind = string.Empty };
        return await scope.AllowsActionAsync(probe, EmployeeBankAccountAccess.Scope, ApprovePermission, source, cancellationToken).ConfigureAwait(false)
            && await scope.AllowsAsync(probe, EmployeeBankAccountAccess.Scope, "update", source, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The dry run of the approval (the inbox's "can approve"): every check of <see cref="ApplyAsync"/>, nothing written.</summary>
    public Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        RunAsync(change, transaction, apply: false, cancellationToken);

    public Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken) =>
        RunAsync(change, transaction, apply: true, cancellationToken);

    private async Task<HeldChangeProblem?> RunAsync(HeldChange change, DbTransaction transaction, bool apply, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(transaction);
        if (BankPlan.Read(change.Payload) is not { } plan)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (apply)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.employments where id = {plan.EmploymentId} for update", cancellationToken).ConfigureAwait(false);
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == plan.EmploymentId && e.CompanyId == plan.CompanyId, cancellationToken).ConfigureAwait(false);
        if (employment is null)
        {
            return new HeldChangeProblem("errors.data.not_found");
        }

        if (!CurrentStatuses.Contains(employment.Status))
        {
            return new HeldChangeProblem(EmploymentService.NotCurrent);
        }

        // Nobody decides a change of their own pay accounts (FR-XM-32), of whichever of their employments (R-3712).
        if (await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false))
        {
            return new HeldChangeProblem(OwnAccount, Forbidden: true);
        }

        // What a sign-in asked for in the employee's name stands only while it is theirs and may be used (R-3711): HR refuses it, and the person asks again.
        if (Own && (employment.UserRef != change.RequestedBy || !await services.GetRequiredService<IUserDirectory>().IsActiveAsync(change.RequestedBy, transaction, cancellationToken).ConfigureAwait(false)))
        {
            return new HeldChangeProblem(SignInEnded);
        }

        var tracked = await db.Set<EmployeeBankAccount>().Where(a => a.EmploymentId == plan.EmploymentId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var (ops, over) = await OpsAsync(tracked, plan, cancellationToken).ConfigureAwait(false);
        if (over is not null)
        {
            return new HeldChangeProblem(over);
        }

        var (after, stale) = BankAccountPlanner.Simulate(tracked, ops);
        if (stale is not null)
        {
            return new HeldChangeProblem(stale);
        }

        if (PaySplit.Check(BankAccountPlanner.Split(after!)) is { } split)
        {
            return new HeldChangeProblem(split.ErrorKey);
        }

        // The ghost-employee check again, under the blind-index locks: a person who got the same account after the request (for
        // example through another request approved first) voids it; the requester must ask again and answer the warning (review S1.20d
        // finding 1).
        var indexes = BankAccountPlanner.NewIndexes(tracked, ops);
        if (apply)
        {
            await BankAccountPlanner.LockIndexesAsync(db, indexes, cancellationToken).ConfigureAwait(false);
        }

        var others = await BankAccountPlanner.OtherPersonsAsync(db, employment.PersonId, indexes, cancellationToken).ConfigureAwait(false);
        if (!Own && others.Except(plan.Matched ?? []).Any())
        {
            return new HeldChangeProblem(BankAccountPlanner.DuplicateSince);
        }

        var now = clock.UtcNow;
        if (!apply)
        {
            // The inbox's dry run: the full apply against the database rules, undone at once (review S1.20d finding 3).
            await transaction.SaveAsync("bank_check", cancellationToken).ConfigureAwait(false);
            var trial = await BankAccountPlanner.ApplyAsync(db, plan.CompanyId, plan.EmploymentId, tracked, ops, now, actor.UserId, cancellationToken).ConfigureAwait(false);
            await transaction.RollbackAsync("bank_check", cancellationToken).ConfigureAwait(false);
            return trial is null ? null : new HeldChangeProblem(trial);
        }

        if (await BankAccountPlanner.ApplyAsync(db, plan.CompanyId, plan.EmploymentId, tracked, ops, now, actor.UserId, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return new HeldChangeProblem(refused);
        }

        // The review cases of the warning, now that the account exists; "different people" is the approver's decision (review S1.20d
        // findings 1 and 7).
        db.AddRange(await BankAccountPlanner.CasesAsync(db, employment.PersonId, others, plan.Answer, actor.UserId, now, cancellationToken).ConfigureAwait(false));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>What the change does if it is approved now: for the person's own request never a day before today (R-3715).</summary>
    private async Task<(IReadOnlyList<BankOp> Ops, string? Problem)> OpsAsync(IReadOnlyList<EmployeeBankAccount> current, BankPlan plan, CancellationToken ct) => Own
        ? BankAccountPlanner.StartingOn(current, plan.Ops, await services.GetRequiredService<EmploymentApplier>().TodayAsync(plan.CompanyId, clock.UtcNow, ct).ConfigureAwait(false), clock.UtcNow)
        : (plan.Ops, null);

    /// <summary>Whoever the change is about refuses it no more than they approve it (FR-XM-32, R-3712).</summary>
    public async Task<HeldChangeProblem?> CheckRejectAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        return await EmploymentAsync(db, change, cancellationToken).ConfigureAwait(false) is { } employment && await OwnEmployment.IsAsync(db, employment, actor.UserId, cancellationToken).ConfigureAwait(false)
            ? new HeldChangeProblem(OwnAccount, Forbidden: true)
            : null;
    }

    /// <summary>The employee hears of the answer on the sign-in they have now, also when an earlier one asked (R-3711).</summary>
    public async Task<Guid> ToldAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        return (Own ? (await EmploymentAsync(db, change, cancellationToken).ConfigureAwait(false))?.UserRef : null) ?? change.RequestedBy;
    }

    private static async Task<Employment?> EmploymentAsync(HrmDbContext db, HeldChange change, CancellationToken ct) => BankPlan.Read(change.Payload) is { } plan
        ? await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == plan.EmploymentId, ct).ConfigureAwait(false)
        : null;

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (BankPlan.Read(change.Payload) is not { } plan)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        var who = await (from e in db.Set<Employment>().AsNoTracking()
                         join p in db.Set<Person>().AsNoTracking() on e.PersonId equals p.Id
                         where e.Id == plan.EmploymentId
                         select new { e.EmployeeNo, Person = p, Employment = e }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var subject = who is null ? null : new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = $"{who.EmployeeNo} {PersonService.DisplayName(who.Person)}",
            ["ur"] = $"{who.EmployeeNo} {who.Person.NameLocal ?? PersonService.DisplayName(who.Person)}",
        };
        // The account's title is personal data: as the approver's field rules show it for this very person, and named for the access log (S1.92, R-2656).
        var probe = new EmployeeBankAccount { CompanyId = plan.CompanyId, EmploymentId = plan.EmploymentId, PaymentMode = string.Empty, SplitKind = string.Empty };
        var readable = new DbContextScopeSource(db);
        var access = (await (await fields.PlanAsync(EmployeeBankAccountAccess.Fields, EmployeeBankAccountAccess.Scope, "read", readable, cancellationToken).ConfigureAwait(false))
            .ResolveAsync([probe], readable, cancellationToken).ConfigureAwait(false))[0];
        var shown = new SortedSet<string>(StringComparer.Ordinal);
        var details = new List<HeldChangeDetail>();
        // One's own request in one's own words, whatever other rights one holds: what was asked, and nothing about anybody else (R-3621, R-3710).
        var asker = Own && change.RequestedBy == actor.UserId;
        var about = asker || (Own && who is not null && await OwnEmployment.IsAsync(db, who.Employment, actor.UserId, cancellationToken).ConfigureAwait(false));
        var current = await db.Set<EmployeeBankAccount>().AsNoTracking().Where(a => a.EmploymentId == plan.EmploymentId).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ops = asker ? plan.Ops : (await OpsAsync(current, plan, cancellationToken).ConfigureAwait(false)).Ops;
        foreach (var op in ops)
        {
            details.Add(new HeldChangeDetail("changes.detail.operation", "key", Text: op.Action switch
            {
                "add" => "changes.operation.create",
                "remove" => "changes.operation.delete",
                _ => "changes.operation.update",
            }));
            details.Add(new HeldChangeDetail("hrm.bank_account.detail.priority", "text", Text: op.Priority.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            if (op.Action is "add" or "change")
            {
                // Codes as keys of the HR texts, so the approver reads words in their language (review S1.20d finding 9).
                details.Add(new HeldChangeDetail("hrm.bank_account.detail.payment_mode", "key", Text: "hrm.bank_account.mode." + op.PaymentMode));
                details.Add(new HeldChangeDetail("hrm.bank_account.detail.split", "key", Text: "hrm.bank_account.split." + op.SplitKind));
                if (op.SplitValue is { } value)
                {
                    details.Add(new HeldChangeDetail("hrm.bank_account.detail.split_value", "text", Text: value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)));
                }
            }

            if ((asker ? op.AccountTitle : PersonNames.Part(access, "account_title", op.AccountTitle, shown)) is { } title)
            {
                details.Add(new HeldChangeDetail("changes.detail.accountTitle", "text", Text: title));
            }

            if (op.AccountNumberLast4 is not null)
            {
                details.Add(new HeldChangeDetail("changes.detail.accountNumber", "text", Text: "****" + op.AccountNumberLast4));
            }

            if (op.IbanLast4 is not null)
            {
                details.Add(new HeldChangeDetail("changes.detail.iban", "text", Text: "****" + op.IbanLast4));
            }

            if (op.From is { } from)
            {
                details.Add(new HeldChangeDetail("changes.detail.from", "date", Date: from));
            }

            if (op.ValidTo is { } to)
            {
                details.Add(new HeldChangeDetail(op.Action == "end" ? "changes.detail.endDate" : "changes.detail.to", "date", Date: to));
            }
        }

        if (Own && !asker)
        {
            if (!ops.SequenceEqual(plan.Ops))
            {
                details.Add(new HeldChangeDetail("hrm.bank_account.detail.day", "key", Text: "hrm.bank_account.day.moved")); // a day asked for has passed (R-3715)
            }

            if (current.Count > 0)
            {
                details.Add(new HeldChangeDetail("hrm.bank_account.detail.older_pay", "key", Text: "hrm.bank_account.older_pay")); // pay that is late (R-3717)
            }
        }

        // The ghost-employee warning the requester answered: the other person (named only when the approver may read them) and the
        // answer, so the approver decides knowing it (review S1.20d finding 1).
        var matched = about ? [] : Own ? await SameAccountAsync(db, plan, current, cancellationToken).ConfigureAwait(false) : plan.Matched ?? [];
        if (matched.Count > 0)
        {
            var source = new DbContextScopeSource(db);
            foreach (var other in await db.Set<Person>().AsNoTracking().Where(p => matched.Contains(p.Id)).OrderBy(p => p.PersonNo).ToListAsync(cancellationToken).ConfigureAwait(false))
            {
                details.Add(await scope.AllowsAsync(other, PersonAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false)
                    ? new HeldChangeDetail("hrm.bank_account.detail.same_account", "names", Names: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["en"] = $"{other.PersonNo} {PersonService.DisplayName(other)}",
                        ["ur"] = $"{other.PersonNo} {other.NameLocal ?? PersonService.DisplayName(other)}",
                    })
                    : new HeldChangeDetail("hrm.bank_account.detail.same_account", "key", Text: "hrm.bank_account.detail.person_not_shown"));
            }

            details.Add(new HeldChangeDetail("hrm.bank_account.detail.answer", "key", Text: "hrm.bank_account.answer." + (Own ? BankAccountPlanner.OwnAnswer : plan.Answer ?? "review")));
        }

        return new HeldChangeDescription(subject, details, Shown: shown.Count == 0 ? null : [new HeldChangeShown(EmployeeBankAccountAccess.Scope.Resource, plan.EmploymentId, [.. shown])]);
    }

    /// <summary>The other persons who have an account of this change today.</summary>
    private static async Task<IReadOnlyList<Guid>> SameAccountAsync(HrmDbContext db, BankPlan plan, IReadOnlyList<EmployeeBankAccount> current, CancellationToken ct)
    {
        var person = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == plan.EmploymentId).Select(e => e.PersonId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return await BankAccountPlanner.OtherPersonsAsync(db, person, BankAccountPlanner.NewIndexes(current, plan.Ops), ct).ConfigureAwait(false);
    }

    /// <summary>An HR context on the approval's connection and transaction, so the rows and their audit entries commit with the decision.</summary>
    private async Task<HrmDbContext> OnAsync(DbTransaction transaction, CancellationToken ct)
    {
        var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        return db;
    }
}

/// <summary>
/// The approval of a change the employee asked for about their own accounts (slice G4, R-3620, R-3621; FR-HRM-MOB-62, FR-XM-32): the same checks, rights and application. Who else has the account
/// is looked up when the approver reads it and again when it is applied, because the person asking was never told and cannot answer; each opens a review case.
/// </summary>
internal sealed class OwnBankAccountRequestHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor, IFieldAccess fields)
    : BankAccountChangeHandler(services, scope, clock, actor, fields)
{
    public override string Kind => BankAccountPlanner.OwnKind;

    protected override bool Own => true;
}
