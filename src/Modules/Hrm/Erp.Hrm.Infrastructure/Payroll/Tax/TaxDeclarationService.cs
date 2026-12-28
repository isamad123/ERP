using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Contracts.Policies;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>
/// Tax declarations (slice S1.36b Build item 8, FR-HRM-PAY-19, FR-XM-32, GHR-06). The employee keeps one declaration per employment and tax year (the current tax year of
/// their <c>tax_rule</c>): lines of the credit kinds the rule allows, each with a declared amount and its proof files (attached under the owner type
/// <c>hrm.tax_declarations</c>, clean, current). Submitting sends it through document type <c>hrm.tax_declaration</c> (payroll officer); a verifier with
/// <c>hrm.pay.tax.verify</c> who is not the declarant decides each pending line: verified (an amount from zero to the declared amount; a reason below it) or rejected (a
/// reason). A verified line counts in the tax calculation from the next run and never changes again (database rule); a pending or rejected line never counts. The request
/// is approved only when no line is pending; rejecting it rejects the pending lines. A verified or rejected declaration can take new lines (it goes back to draft; its
/// decided lines keep counting). Amounts are shown to HR only with the salary class of the lines. Dates are the company's (injected clock).
/// </summary>
internal sealed class TaxDeclarationService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    IPolicyResolver policies,
    IRecordFiles files,
    IWorkflowService workflow,
    EmploymentApplier applier,
    ICallerAccess caller,
    TaxpayerClassEvaluator classes) : ITaxDeclarationService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ the employee's own

    public async Task<PeopleResult> MineAsync(Guid? employmentId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.Declare, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await OwnEmploymentAsync(employmentId, ct).ConfigureAwait(false) is not { } employment)
        {
            return PeopleResult.Invalid(TaxDeclarationRules.NoEmployment);
        }

        var (year, kinds, unitKinds) = await YearAndKindsAsync(employment, ct).ConfigureAwait(false);
        var declarations = await db.Set<TaxDeclaration>().AsNoTracking().Where(d => d.EmploymentId == employment.Id).OrderByDescending(d => d.TaxYear).ToListAsync(ct).ConfigureAwait(false);
        var views = new List<object>();
        foreach (var d in declarations)
        {
            views.Add(await ViewAsync(d, amounts: true, canDecide: false, ct).ConfigureAwait(false));
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            employmentId = employment.Id,
            employeeNo = employment.EmployeeNo,
            companyId = employment.CompanyId,
            currentTaxYear = year,
            creditKinds = kinds,
            unitKinds,
            declarations = views,
        });
    }

    public async Task<PeopleResult> SaveAsync(int taxYear, TaxDeclarationInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.Declare, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await OwnEmploymentAsync(input.EmploymentId, ct).ConfigureAwait(false) is not { } employment)
        {
            return PeopleResult.Invalid(TaxDeclarationRules.NoEmployment);
        }

        var (year, kinds, unitKinds) = await YearAndKindsAsync(employment, ct).ConfigureAwait(false);
        if (year is null)
        {
            return PeopleResult.Conflict(TaxDeclarationRules.NoRule);
        }

        if (taxYear != year)
        {
            return PeopleResult.Invalid(TaxDeclarationRules.NotCurrentYear);
        }

        var lines = input.Lines ?? [];
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (lines.Count > TaxDeclarationRules.MostLines)
        {
            errors["lines"] = [TaxDeclarationRules.TooManyLines];
        }

        for (var n = 0; n < lines.Count; n++)
        {
            var l = lines[n];
            if (string.IsNullOrWhiteSpace(l.Kind) || !kinds.Contains(l.Kind.Trim(), StringComparer.Ordinal))
            {
                errors[$"lines[{n}].kind"] = [string.IsNullOrWhiteSpace(l.Kind) ? TaxDeclarationRules.Required : TaxDeclarationRules.KindNotAllowed];
            }

            if (TaxDeclarationRules.CheckAmount(l.DeclaredAmount, zeroAllowed: false) is { } amount)
            {
                errors[$"lines[{n}].declaredAmount"] = [amount];
            }

            // S1.54c G3: a kind whose credit caps per unit needs its count; no other kind takes one.
            if (TaxDeclarationRules.CheckUnits(l.Units, needed: l.Kind is { } k && unitKinds.Contains(k.Trim(), StringComparer.Ordinal)) is { } units)
            {
                errors[$"lines[{n}].units"] = [units];
            }

            if ((l.FileIds?.Count ?? 0) > TaxDeclarationRules.MostFiles)
            {
                errors[$"lines[{n}].fileIds"] = [TaxDeclarationRules.ProofUnknown];
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        return await InTransactionAsync(employment.Id, async () =>
        {
            var now = clock.UtcNow;
            var declaration = await db.Set<TaxDeclaration>().FirstOrDefaultAsync(d => d.EmploymentId == employment.Id && d.TaxYear == taxYear, ct).ConfigureAwait(false);
            var created = declaration is null;
            if (declaration is null)
            {
                declaration = new TaxDeclaration
                {
                    Id = Guid.CreateVersion7(now), CompanyId = employment.CompanyId, EmploymentId = employment.Id, TaxYear = taxYear, Status = TaxDeclarationRules.Draft,
                    CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId,
                };
                db.Add(declaration);
                await db.SaveChangesAsync(ct).ConfigureAwait(false); // the lines name it
            }
            else if (declaration.Status == TaxDeclarationRules.Submitted)
            {
                return PeopleResult.Conflict(TaxDeclarationRules.Waiting);
            }

            var current = await db.Set<TaxDeclarationLine>().Where(l => l.DeclarationId == declaration.Id).ToListAsync(ct).ConfigureAwait(false);
            var attached = (await files.CurrentDetailsAsync(TaxNames.DeclarationOwnerType, declaration.Id, db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false))
                .Where(f => f.Status is FileStatuses.Clean or FileStatuses.Uploading).Select(f => f.Id).ToHashSet();
            var kept = new HashSet<Guid>();
            for (var n = 0; n < lines.Count; n++)
            {
                var l = lines[n];
                var fileIds = (l.FileIds ?? []).Distinct().ToArray();
                if (fileIds.Any(f => !attached.Contains(f)))
                {
                    errors[$"lines[{n}].fileIds"] = [TaxDeclarationRules.ProofUnknown];
                    continue;
                }

                if (l.Id is { } id)
                {
                    var row = current.FirstOrDefault(x => x.Id == id);
                    if (row is null)
                    {
                        errors[$"lines[{n}].id"] = ["errors.data.not_found"];
                        continue;
                    }

                    if (row.Status != TaxDeclarationRules.Pending)
                    {
                        errors[$"lines[{n}].id"] = [TaxDeclarationRules.LineDecided];
                        continue;
                    }

                    kept.Add(id);
                    if (row.Kind != l.Kind!.Trim() || row.DeclaredAmount != l.DeclaredAmount!.Value || row.DeclaredUnits != l.Units || !row.FileIds.SequenceEqual(fileIds))
                    {
                        row.Kind = l.Kind.Trim();
                        row.DeclaredAmount = l.DeclaredAmount!.Value;
                        row.DeclaredUnits = l.Units;
                        row.FileIds = fileIds;
                        EmploymentApplier.Bump(row, now, actor.UserId);
                    }

                    continue;
                }

                db.Add(new TaxDeclarationLine
                {
                    Id = Guid.CreateVersion7(now), DeclarationId = declaration.Id, Kind = l.Kind!.Trim(), DeclaredAmount = l.DeclaredAmount!.Value, DeclaredUnits = l.Units, FileIds = fileIds,
                    Status = TaxDeclarationRules.Pending, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId,
                });
            }

            if (errors.Count > 0)
            {
                return PeopleResult.Fields(errors);
            }

            // A pending line left out of the list is removed; decided lines are never sent and stay.
            db.RemoveRange(current.Where(r => r.Status == TaxDeclarationRules.Pending && !kept.Contains(r.Id)));
            if (declaration.Status != TaxDeclarationRules.Draft)
            {
                declaration.Status = TaxDeclarationRules.Draft;
            }

            if (!created)
            {
                EmploymentApplier.Bump(declaration, now, actor.UserId);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(created ? PeopleOutcome.Created : PeopleOutcome.Done, Body: await ViewAsync(declaration, amounts: true, canDecide: false, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SubmitAsync(int taxYear, Guid? employmentId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.Declare, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (await OwnEmploymentAsync(employmentId, ct).ConfigureAwait(false) is not { } employment)
        {
            return PeopleResult.Invalid(TaxDeclarationRules.NoEmployment);
        }

        return await InTransactionAsync(employment.Id, async () =>
        {
            var declaration = await db.Set<TaxDeclaration>().FirstOrDefaultAsync(d => d.EmploymentId == employment.Id && d.TaxYear == taxYear, ct).ConfigureAwait(false);
            if (declaration is null)
            {
                return PeopleResult.NotFound;
            }

            if (declaration.Status == TaxDeclarationRules.Submitted)
            {
                return PeopleResult.Conflict(TaxDeclarationRules.Waiting);
            }

            var pending = await db.Set<TaxDeclarationLine>().Where(l => l.DeclarationId == declaration.Id && l.Status == TaxDeclarationRules.Pending).ToListAsync(ct).ConfigureAwait(false);
            if (pending.Count == 0)
            {
                return PeopleResult.Conflict(TaxDeclarationRules.NothingToSubmit);
            }

            // Every pending line carries proof (S1.36 Build item 8: lines with proof files); the files must still be current and clean.
            var tx = db.Database.CurrentTransaction!.GetDbTransaction();
            var clean = (await files.CurrentDetailsAsync(TaxNames.DeclarationOwnerType, declaration.Id, tx, ct).ConfigureAwait(false))
                .Where(f => f.Status == FileStatuses.Clean).Select(f => f.Id).ToHashSet();
            var missing = pending.Where(l => l.FileIds.Length == 0 || l.FileIds.Any(f => !clean.Contains(f))).Select(l => l.Id).ToList();
            if (missing.Count > 0)
            {
                return PeopleResult.Conflict(TaxDeclarationRules.ProofRequired, new Dictionary<string, object?> { ["lines"] = missing });
            }

            var now = clock.UtcNow;
            declaration.Status = TaxDeclarationRules.Submitted;
            declaration.SubmittedAt = now;
            declaration.RejectReason = null;
            EmploymentApplier.Bump(declaration, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["company"] = JsonSerializer.SerializeToElement(declaration.CompanyId.ToString()),
                ["employee_no"] = JsonSerializer.SerializeToElement(employment.EmployeeNo),
                ["tax_year"] = JsonSerializer.SerializeToElement(declaration.TaxYear),
                ["lines"] = JsonSerializer.SerializeToElement(pending.Count),
            };
            if (employment.UserRef is { } employee)
            {
                values["employee"] = JsonSerializer.SerializeToElement(employee.ToString());
            }

            // A request returned for correction goes back on the same route; any other (first, or after a verified or rejected round) is a new request.
            var returned = declaration.WorkflowInstanceId is { } instance
                && await db.Database.SqlQuery<string>($"select status as \"Value\" from wf.workflow_instances where id = {instance}").FirstOrDefaultAsync(ct).ConfigureAwait(false) == "returned";
            var started = returned
                ? await workflow.ResubmitAsync(TaxNames.DeclarationDocumentType, declaration.Id, values, tx, ct).ConfigureAwait(false)
                : await workflow.StartAsync(new WorkflowStartRequest(TaxNames.DeclarationDocumentType, declaration.Id, declaration.CompanyId, employment.UserRef is { } s ? [s] : [], values), tx, ct).ConfigureAwait(false);
            declaration.WorkflowInstanceId = started.InstanceId;
            declaration.RowVersion++;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { id = declaration.Id, status = declaration.Status, instanceId = started.InstanceId, lines = pending.Count, rowVersion = declaration.RowVersion });
        }, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ verification

    public async Task<PeopleResult> QueueAsync(string? status, int? taxYear, int page, int pageSize, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.DeclarationsRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var q = await scope.ApplyAsync(db.Set<TaxDeclaration>().AsNoTracking(), TaxDeclarationAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(status))
        {
            q = q.Where(d => d.Status == status);
        }

        if (taxYear is { } y)
        {
            q = q.Where(d => d.TaxYear == y);
        }

        var size = Math.Clamp(pageSize <= 0 ? 50 : pageSize, 1, 200);
        var number = Math.Max(1, page);
        var total = await q.CountAsync(ct).ConfigureAwait(false);
        var rows = await (from d in q
                          join e in db.Set<Employment>().AsNoTracking() on d.EmploymentId equals e.Id
                          orderby d.Status == TaxDeclarationRules.Submitted descending, d.SubmittedAt, d.Id
                          select new
                          {
                              d.Id, d.CompanyId, d.EmploymentId, e.EmployeeNo, d.TaxYear, d.Status, d.SubmittedAt, d.DecidedAt,
                              Pending = db.Set<TaxDeclarationLine>().Count(l => l.DeclarationId == d.Id && l.Status == TaxDeclarationRules.Pending),
                              Verified = db.Set<TaxDeclarationLine>().Count(l => l.DeclarationId == d.Id && l.Status == TaxDeclarationRules.Verified),
                              Rejected = db.Set<TaxDeclarationLine>().Count(l => l.DeclarationId == d.Id && l.Status == TaxDeclarationRules.Rejected),
                          }).Skip((number - 1) * size).Take(size).ToListAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { total, page = number, pageSize = size, items = rows });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        var declaration = await db.Set<TaxDeclaration>().AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct).ConfigureAwait(false);
        if (declaration is null)
        {
            return PeopleResult.NotFound;
        }

        var own = await db.Set<Employment>().AsNoTracking().AnyAsync(e => e.Id == declaration.EmploymentId && e.UserRef == actor.UserId, ct).ConfigureAwait(false);
        if (own && await permissions.HasPermissionAsync(TaxPermissions.Declare, ct).ConfigureAwait(false))
        {
            return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(declaration, amounts: true, canDecide: false, ct).ConfigureAwait(false));
        }

        if (!await permissions.HasPermissionAsync(TaxPermissions.DeclarationsRead, ct).ConfigureAwait(false)
            || !await scope.AllowsAsync(declaration, TaxDeclarationAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var amounts = await AmountsVisibleAsync(declaration, "read", ct).ConfigureAwait(false);
        var canDecide = !own && declaration.Status == TaxDeclarationRules.Submitted && await permissions.HasPermissionAsync(TaxPermissions.Verify, ct).ConfigureAwait(false)
            && await scope.AllowsActionAsync(declaration, TaxDeclarationAccess.Scope, TaxPermissions.Verify, Source, ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(declaration, amounts, canDecide, ct).ConfigureAwait(false));
    }

    public async Task<PeopleResult> DecideLineAsync(Guid id, Guid lineId, TaxLineDecision decision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.Verify, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<TaxDeclaration>().AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsAsync(peek, TaxDeclarationAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        // The verify grant itself must cover the declaration's company (review S1.36b finding 6): no table scope covers this permission.
        if (!await caller.CoversCompanyAsync(TaxPermissions.Verify, peek.CompanyId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // Nobody verifies their own declaration, nor one they made (FR-XM-32).
        var declarant = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == peek.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (declarant == actor.UserId || peek.CreatedBy == actor.UserId)
        {
            return PeopleResult.Forbidden(TaxDeclarationRules.OwnDeclaration);
        }

        // The verifier decides an amount, so they must be able to change the salary-class verified amount (GHR-06).
        if (!await AmountsVisibleAsync(peek, "update", ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(TaxDeclarationRules.AmountsHidden);
        }

        return await InTransactionAsync(peek.EmploymentId, async () =>
        {
            var declaration = await db.Set<TaxDeclaration>().FirstAsync(d => d.Id == id, ct).ConfigureAwait(false);
            if (declaration.Status != TaxDeclarationRules.Submitted)
            {
                return PeopleResult.Conflict(TaxDeclarationRules.NotWaiting);
            }

            var line = await db.Set<TaxDeclarationLine>().FirstOrDefaultAsync(l => l.Id == lineId && l.DeclarationId == id, ct).ConfigureAwait(false);
            if (line is null)
            {
                return PeopleResult.NotFound;
            }

            if (line.Status != TaxDeclarationRules.Pending)
            {
                return PeopleResult.Conflict(TaxDeclarationRules.LineDecided);
            }

            if (TaxDeclarationRules.CheckDecision(decision, line.DeclaredAmount, line.DeclaredUnits) is { } problem)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { [problem.Field] = [problem.Key] });
            }

            var now = clock.UtcNow;
            line.Status = decision.Decision == "verify" ? TaxDeclarationRules.Verified : TaxDeclarationRules.Rejected;
            line.VerifiedAmount = decision.Decision == "verify" ? decision.VerifiedAmount : null;
            line.VerifiedUnits = decision.Decision == "verify" ? decision.VerifiedUnits : null;
            line.DecisionReason = string.IsNullOrWhiteSpace(decision.Reason) ? null : decision.Reason.Trim();
            line.DecidedBy = actor.UserId;
            line.DecidedAt = now;
            EmploymentApplier.Bump(line, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (line.Status == TaxDeclarationRules.Verified)
            {
                // The proof of a verified line can no longer be deleted (review finding 3, CR-109 S1.36b detail n); the line itself never changes (database rule).
                await files.HoldAsync(line.FileIds, $"{TaxNames.DeclarationOwnerType}/{declaration.Id}/{line.Id}", db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
            }

            // S1.54d G12 (CR-126 S1.54d detail d): a decided line of an other-income kind changes the class test's input, so the class is evaluated again and recorded with
            // its inputs in the same transaction (a problem, such as no threshold table, leaves the earlier record; the calculation never guesses).
            var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == declaration.EmploymentId, ct).ConfigureAwait(false);
            var today = await applier.TodayAsync(employment.CompanyId, now, ct).ConfigureAwait(false);
            var (classRule, _, _) = await classes.RuleOnAsync(employment, today, ct).ConfigureAwait(false);
            if (classRule?.TaxpayerClass is { } test && test.OtherIncomeKinds.Contains(line.Kind, StringComparer.Ordinal)
                && TaxElections.TaxYearOf(today, classRule.TaxYearStartMonth) == declaration.TaxYear)
            {
                await classes.EvaluateAsync(employment, today, TaxElections.BasisDeclaration, declaration.Id, actor.UserId, ct).ConfigureAwait(false);
            }

            return new PeopleResult(PeopleOutcome.Done, Body: await ViewAsync(declaration, amounts: true, canDecide: true, ct).ConfigureAwait(false));
        }, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ parts

    private async Task<Employment?> OwnEmploymentAsync(Guid? employmentId, CancellationToken ct)
    {
        var user = actor.UserId;
        var mine = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == user && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.JoiningDate).ThenBy(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
        return employmentId is { } id ? mine.FirstOrDefault(e => e.Id == id) : mine.FirstOrDefault();
    }

    /// <summary>
    /// The current tax year of the employee's tax rule on the company's date, the credit kinds it allows and those that need a count (a per-unit limit, S1.54c G3);
    /// none and null without a rule.
    /// </summary>
    private async Task<(int? Year, IReadOnlyList<string> Kinds, IReadOnlyList<string> UnitKinds)> YearAndKindsAsync(Employment employment, CancellationToken ct)
    {
        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var resolution = await policies.ResolveAsync(employment.Id, TaxRulePolicy.PolicyType, today, ct).ConfigureAwait(false);
        if (resolution?.Policy is not { } match)
        {
            return (null, [], []);
        }

        try
        {
            var rule = TaxRulePolicy.Read(match.Parameters);
            // S1.54d G12: the other-income kinds of the class test are declared like credits (they never reduce the tax; a decision re-evaluates the class).
            return (TaxDeclarationRules.TaxYearOf(today, rule.TaxYearStartMonth), [.. rule.Credits.Select(c => c.Kind).Concat(rule.TaxpayerClass?.OtherIncomeKinds ?? []).Distinct(StringComparer.Ordinal)],
                [.. rule.Credits.Where(c => c.NeedsUnits).Select(c => c.Kind)]);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return (null, [], []);
        }
    }

    private async Task<bool> AmountsVisibleAsync(TaxDeclaration declaration, string action, CancellationToken ct)
    {
        // The lines' generated writes are closed (no update permission exists to judge by), so both are read from the roles that read lines: the verifier needs the
        // salary class editable there (payroll officers and managers by their baseline roles).
        var plan = await fields.PlanAsync(TaxDeclarationLineAccess.Fields, TaxDeclarationAccess.Scope, "read", Source, ct).ConfigureAwait(false); // for this person's declaration (S1.84b, R-2297)
        var map = (await plan.ResolveAsync([declaration], Source, ct).ConfigureAwait(false))[0];
        return action == "read" ? map.Of("declared_amount") >= FieldAccessLevel.ReadOnly : map.Of("verified_amount") >= FieldAccessLevel.Editable;
    }

    private async Task<object> ViewAsync(TaxDeclaration d, bool amounts, bool canDecide, CancellationToken ct)
    {
        var lines = await db.Set<TaxDeclarationLine>().AsNoTracking().Where(l => l.DeclarationId == d.Id).OrderBy(l => l.CreatedAt).ThenBy(l => l.Id).ToListAsync(ct).ConfigureAwait(false);
        var employeeNo = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == d.EmploymentId).Select(e => e.EmployeeNo).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return new
        {
            id = d.Id,
            companyId = d.CompanyId,
            employmentId = d.EmploymentId,
            employeeNo,
            taxYear = d.TaxYear,
            status = d.Status,
            submittedAt = d.SubmittedAt,
            decidedAt = d.DecidedAt,
            rejectReason = d.RejectReason,
            instanceId = d.WorkflowInstanceId,
            rowVersion = d.RowVersion,
            amountsShown = amounts,
            canDecide,
            lines = lines.Select(l => new
            {
                id = l.Id,
                kind = l.Kind,
                declaredAmount = amounts ? l.DeclaredAmount.ToString("0.00##", System.Globalization.CultureInfo.InvariantCulture) : null,
                verifiedAmount = amounts ? l.VerifiedAmount?.ToString("0.00##", System.Globalization.CultureInfo.InvariantCulture) : null,
                declaredUnits = amounts ? l.DeclaredUnits : null,
                verifiedUnits = amounts ? l.VerifiedUnits : null,
                status = l.Status,
                reason = l.DecisionReason,
                decidedBy = l.DecidedBy,
                decidedAt = l.DecidedAt,
                fileIds = l.FileIds,
            }).ToList(),
        };
    }

    /// <summary>One transaction under the employment's declaration lock; lock and deadlock refusals become a conflict.</summary>
    private async Task<PeopleResult> InTransactionAsync(Guid employmentId, Func<Task<PeopleResult>> work, CancellationToken ct)
    {
        try
        {
            var strategy = db.Database.CreateExecutionStrategy();
            PeopleResult result = PeopleResult.NotFound;
            await strategy.ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.tax_declaration:" + employmentId.ToString("D")}, 0))", ct).ConfigureAwait(false);
                result = await work().ConfigureAwait(false);
                if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending)
                {
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
            return result;
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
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
    }
}
