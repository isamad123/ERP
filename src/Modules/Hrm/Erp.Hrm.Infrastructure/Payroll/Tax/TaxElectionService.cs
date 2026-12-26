using System.Globalization;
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
using Erp.Hrm.Infrastructure.Payroll.Engine;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Payroll.Tax;

/// <summary>
/// Tax elections and the taxpayer class (slice S1.54 part d, gaps G11 and G12; CR-126 S1.54d detail c, d; FR-HRM-PAY-17, -18, -19, FR-XM-32, GHR-06).
/// <para>An election is recorded by payroll (<see cref="TaxElectionPermissions.Record"/>) for an employee in scope with the written election and the proof of the earlier years'
/// figures (files under the owner type <c>hrm.tax_elections</c>, owner id the employment, clean and current); the tax rule in force must offer the kind. A tax verifier who
/// neither recorded it nor is the employee verifies or rejects it (FR-XM-32); a verified election counts from the next calculation and never changes (database rule), and its
/// proof goes on legal hold. No election means current-year slabs.</para>
/// <para>The class of a tax year is evaluated from the rule's test: the expected annual salary (the compensation in force on the day, components counted by the rule's taxable
/// base flags, times the pay group's periods of the tax year) against the verified other income the employee declared. Each evaluation is a new record with its inputs (the
/// daily job at the start of the year, a declaration decision on each change, or payroll on demand); the tax calculation reads the latest record and never guesses.</para>
/// Amounts are shown with the salary class of the figures only, and every answer that shows them is in the access log. Dates are the company's (injected clock).
/// </summary>
internal sealed class TaxElectionService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ICallerAccess caller,
    IRecordFiles files,
    ISensitiveAccessLog accessLog,
    TaxpayerClassEvaluator classes,
    EmploymentApplier applier) : ITaxElectionService
{
    private static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ elections

    public async Task<PeopleResult> ListAsync(Guid? companyId, int? taxYear, string? status, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxElectionPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = db.Set<TaxElection>().AsNoTracking().AsQueryable();
        if (companyId is { } c)
        {
            query = query.Where(e => e.CompanyId == c);
        }

        if (taxYear is { } y)
        {
            query = query.Where(e => e.TaxYear == y);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(e => e.Status == status);
        }

        query = await scope.ApplyAsync(query, TaxElectionAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var rows = await query.OrderByDescending(e => e.CreatedAt).ThenBy(e => e.Id).Take(500).ToListAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = await ViewsAsync(rows, ct).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> ForEmploymentAsync(Guid employmentId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxElectionPermissions.Read, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        if (employment is null || !await InScopeAsync(employment, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var rows = await db.Set<TaxElection>().AsNoTracking().Where(e => e.EmploymentId == employmentId).OrderByDescending(e => e.TaxYear).ThenByDescending(e => e.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new { items = await ViewsAsync(rows, ct).ConfigureAwait(false) });
    }

    public async Task<PeopleResult> RecordAsync(Guid employmentId, TaxElectionInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxElectionPermissions.Record, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == employmentId, ct).ConfigureAwait(false);
        if (employment is null || !await InScopeAsync(employment, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await caller.CoversCompanyAsync(TaxElectionPermissions.Record, employment.CompanyId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // The recorder writes the salary-class figures of the earlier years (GHR-06).
        var map = await fields.ForAsync(TaxElectionYearAccess.Fields, "read", employment.CompanyId, ct).ConfigureAwait(false);
        if (map.Of("taxable_income") < FieldAccessLevel.Editable)
        {
            return PeopleResult.Forbidden(TaxElections.AmountsHidden);
        }

        if (input.TaxYear is not { } taxYear || string.IsNullOrWhiteSpace(input.Kind))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { [input.TaxYear is null ? "taxYear" : "kind"] = [TaxElections.KindInvalid] });
        }

        var kind = input.Kind.Trim();
        var (rule, currency) = await RuleAsync(employment, taxYear, ct).ConfigureAwait(false);
        if (rule is null)
        {
            return PeopleResult.Conflict(TaxElections.NoRule);
        }

        var years = (input.Years ?? []).Select(y => (TaxYear: y.TaxYear ?? 0, Income: y.TaxableIncome, y.Tax)).ToList();
        if (TaxElections.CheckYears(kind, taxYear, years, rule.Elections) is { } problem)
        {
            return problem.Key == TaxElections.NotOffered ? PeopleResult.Conflict(problem.Key) : PeopleResult.Fields(new Dictionary<string, string[]> { [problem.Field] = [problem.Key] });
        }

        var fileIds = (input.FileIds ?? []).Distinct().ToList();
        if (fileIds.Count == 0)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["fileIds"] = [TaxElections.ProofRequired] });
        }

        var current = await files.CurrentDetailsAsync(TaxElections.OwnerType, employmentId, null, ct).ConfigureAwait(false);
        if (fileIds.Any(id => !current.Any(f => f.Id == id && f.Status == FileStatuses.Clean)))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["fileIds"] = [TaxElections.ProofUnknown] });
        }

        if (input.Note is { Length: > 1000 })
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["note"] = [TaxElections.AmountInvalid] });
        }

        return await InTransactionAsync(employmentId, async () =>
        {
            if (await db.Set<TaxElection>().AnyAsync(e => e.EmploymentId == employmentId && e.TaxYear == taxYear && e.Kind == kind && (e.Status == TaxElections.Recorded || e.Status == TaxElections.Verified), ct).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(TaxElections.Exists);
            }

            var now = clock.UtcNow;
            var election = new TaxElection
            {
                Id = Guid.CreateVersion7(now),
                CompanyId = employment.CompanyId,
                EmploymentId = employmentId,
                TaxYear = taxYear,
                Kind = kind,
                CurrencyCode = currency,
                FileIds = [.. fileIds],
                Note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim(),
                Status = TaxElections.Recorded,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(election);
            await db.SaveChangesAsync(ct).ConfigureAwait(false); // the election before its years (their foreign key)
            foreach (var y in years.OrderBy(y => y.TaxYear))
            {
                db.Add(new TaxElectionYear
                {
                    Id = Guid.CreateVersion7(now),
                    ElectionId = election.Id,
                    TaxYear = y.TaxYear,
                    TaxableIncome = y.Income!.Value,
                    Tax = y.Tax,
                    CreatedAt = now,
                    CreatedBy = actor.UserId,
                    UpdatedAt = now,
                    UpdatedBy = actor.UserId,
                    RowVersion = 1,
                });
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: (await ViewsAsync([election], ct).ConfigureAwait(false))[0]);
        }, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> DecideAsync(Guid id, TaxElectionDecision decision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxPermissions.Verify, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<TaxElection>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsAsync(peek, TaxElectionAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await caller.CoversCompanyAsync(TaxPermissions.Verify, peek.CompanyId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        // Nobody verifies an election they recorded, nor their own (FR-XM-32).
        var employee = await db.Set<Employment>().AsNoTracking().Where(e => e.Id == peek.EmploymentId).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (peek.CreatedBy == actor.UserId || employee == actor.UserId)
        {
            return PeopleResult.Forbidden(TaxElections.Own);
        }

        // The verifier checks the figures against the proof, so must see them (GHR-06).
        var map = await fields.ForAsync(TaxElectionYearAccess.Fields, "read", peek.CompanyId, ct).ConfigureAwait(false);
        if (map.Of("taxable_income") < FieldAccessLevel.ReadOnly)
        {
            return PeopleResult.Forbidden(TaxElections.AmountsHidden);
        }

        if (decision.Decision is not ("verify" or "reject"))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["decision"] = [TaxElections.DecisionInvalid] });
        }

        if (decision.Decision == "reject" && string.IsNullOrWhiteSpace(decision.Reason))
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [TaxElections.ReasonRequired] });
        }

        return await InTransactionAsync(peek.EmploymentId, async () =>
        {
            var election = await db.Set<TaxElection>().FirstAsync(e => e.Id == id, ct).ConfigureAwait(false);
            if (election.Status != TaxElections.Recorded)
            {
                return PeopleResult.Conflict(TaxElections.NotRecorded);
            }

            if (decision.Decision == "verify")
            {
                // The rule in force must still offer the kind and the figures must still fit it.
                var employment = await db.Set<Employment>().AsNoTracking().FirstAsync(e => e.Id == election.EmploymentId, ct).ConfigureAwait(false);
                var (rule, _) = await RuleAsync(employment, election.TaxYear, ct).ConfigureAwait(false);
                var years = await db.Set<TaxElectionYear>().AsNoTracking().Where(y => y.ElectionId == id).Select(y => new { y.TaxYear, y.TaxableIncome, y.Tax }).ToListAsync(ct).ConfigureAwait(false);
                if (rule is null || TaxElections.CheckYears(election.Kind, election.TaxYear, [.. years.Select(y => (y.TaxYear, (decimal?)y.TaxableIncome, y.Tax))], rule.Elections) is { } problem)
                {
                    return PeopleResult.Conflict(rule is null ? TaxElections.NoRule : TaxElections.NotOffered);
                }
            }

            var now = clock.UtcNow;
            election.Status = decision.Decision == "verify" ? TaxElections.Verified : TaxElections.Rejected;
            election.DecidedBy = actor.UserId;
            election.DecidedAt = now;
            election.DecisionReason = string.IsNullOrWhiteSpace(decision.Reason) ? null : decision.Reason.Trim();
            EmploymentApplier.Bump(election, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (election.Status == TaxElections.Verified)
            {
                // The written election and its proof can no longer be deleted (the verified election never changes).
                await files.HoldAsync(election.FileIds, $"{TaxElections.OwnerType}/{election.Id}", db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
            }

            return new PeopleResult(PeopleOutcome.Done, Body: (await ViewsAsync([election], ct).ConfigureAwait(false))[0]);
        }, ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> WithdrawAsync(Guid id, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxElectionPermissions.Record, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var peek = await db.Set<TaxElection>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct).ConfigureAwait(false);
        if (peek is null || !await scope.AllowsAsync(peek, TaxElectionAccess.Scope, "read", Source, ct).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (!await caller.CoversCompanyAsync(TaxElectionPermissions.Record, peek.CompanyId, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await InTransactionAsync(peek.EmploymentId, async () =>
        {
            var election = await db.Set<TaxElection>().FirstAsync(e => e.Id == id, ct).ConfigureAwait(false);
            if (election.Status != TaxElections.Recorded)
            {
                return PeopleResult.Conflict(TaxElections.NotRecorded);
            }

            var now = clock.UtcNow;
            election.Status = TaxElections.Withdrawn;
            EmploymentApplier.Bump(election, now, actor.UserId);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: (await ViewsAsync([election], ct).ConfigureAwait(false))[0]);
        }, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ taxpayer class

    public async Task<PeopleResult> ClassesAsync(Guid? companyId, int? taxYear, Guid? employmentId, CancellationToken cancellationToken)
    {
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxElectionPermissions.ClassRead, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var query = db.Set<TaxpayerClassRecord>().AsNoTracking().AsQueryable();
        if (companyId is { } c)
        {
            query = query.Where(r => r.CompanyId == c);
        }

        if (taxYear is { } y)
        {
            query = query.Where(r => r.TaxYear == y);
        }

        if (employmentId is { } e)
        {
            query = query.Where(r => r.EmploymentId == e);
        }

        query = await scope.ApplyAsync(query, TaxpayerClassRecordAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var rows = await query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(1000).ToListAsync(ct).ConfigureAwait(false);
        var latest = rows.GroupBy(r => (r.EmploymentId, r.TaxYear)).Select(g => g.First().Id).ToHashSet();
        var ids = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.EmployeeNo, ct).ConfigureAwait(false);
        var maps = await (await fields.PlanAsync(TaxpayerClassRecordAccess.Fields, TaxpayerClassRecordAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ResolveAsync(rows, Source, ct).ConfigureAwait(false);
        var shown = rows.Where((_, i) => maps[i].Of("salary_income") >= FieldAccessLevel.ReadOnly).Select(r => r.Id).ToHashSet(); // person by person (S1.84b, R-2297)

        if (rows.Any(r => shown.Contains(r.Id)))
        {
            await accessLog.RecordAsync(TaxpayerClassRecordAccess.Fields.Resource, null, ["salary_income", "other_income", "salary_share"], "view", rows.Count(r => shown.Contains(r.Id)), ct).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            items = rows.Select(r =>
            {
                var amounts = shown.Contains(r.Id);
                return new
                {
                    id = r.Id,
                    companyId = r.CompanyId,
                    employmentId = r.EmploymentId,
                    employeeNo = numbers.GetValueOrDefault(r.EmploymentId),
                    taxYear = r.TaxYear,
                    classCode = r.ClassCode,
                    basis = r.Basis,
                    current = latest.Contains(r.Id),
                    amountsShown = amounts,
                    salaryIncome = amounts ? Money(r.SalaryIncome) : null,
                    otherIncome = amounts ? Money(r.OtherIncome) : null,
                    salaryShare = amounts ? r.SalaryShare.ToString("0.##########", CultureInfo.InvariantCulture) : null,
                    threshold = r.Threshold.ToString("0.##########", CultureInfo.InvariantCulture),
                    comparison = r.Comparison,
                    currencyCode = r.CurrencyCode,
                    policyVersionId = r.PolicyVersionId,
                    declarationId = r.DeclarationId,
                    createdAt = r.CreatedAt,
                    createdBy = r.CreatedBy,
                };
            }).ToList(),
        });
    }

    public async Task<PeopleResult> EvaluateClassesAsync(TaxClassEvaluateInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var ct = cancellationToken;
        if (!await permissions.HasPermissionAsync(TaxElectionPermissions.ClassEvaluate, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        List<Employment> people;
        Guid companyOf;
        if (input.EmploymentId is { } one)
        {
            var employment = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == one, ct).ConfigureAwait(false);
            if (employment is null || !await InScopeAsync(employment, ct).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            people = [employment];
            companyOf = employment.CompanyId;
        }
        else if (input.CompanyId is { } company)
        {
            people = await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && CurrentStatuses.Contains(e.Status)).OrderBy(e => e.EmployeeNo).ToListAsync(ct).ConfigureAwait(false);
            companyOf = company;
        }
        else
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["companyId"] = ["errors.data.required"] });
        }

        // The evaluate grant must cover the company: every current employee of it is evaluated (one employment: it must also be in the read scope).
        if (!await caller.CoversCompanyAsync(TaxElectionPermissions.ClassEvaluate, companyOf, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var results = new List<object>();
        foreach (var e in people)
        {
            var day = await applier.TodayAsync(e.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
            var outcome = await InTransactionAsync(e.Id, async () =>
            {
                var (record, problem) = await classes.EvaluateAsync(e, day, TaxElections.BasisManual, null, actor.UserId, ct).ConfigureAwait(false);
                return record is null
                    ? new PeopleResult(PeopleOutcome.Done, Body: new { employmentId = e.Id, employeeNo = e.EmployeeNo, problem })
                    : new PeopleResult(PeopleOutcome.Done, Body: new { employmentId = e.Id, employeeNo = e.EmployeeNo, classCode = record.ClassCode, taxYear = record.TaxYear, recordId = record.Id });
            }, ct).ConfigureAwait(false);
            results.Add(outcome.Body ?? new { employmentId = e.Id, problem = outcome.Error });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items = results });
    }

    // ------------------------------------------------------------------ parts

    private async Task<bool> InScopeAsync(Employment employment, CancellationToken ct) =>
        await scope.AllowsAsync(new TaxElection { CompanyId = employment.CompanyId, EmploymentId = employment.Id, Kind = string.Empty, CurrencyCode = string.Empty, Status = string.Empty },
            TaxElectionAccess.Scope, "read", Source, ct).ConfigureAwait(false);

    /// <summary>The employee's tax rule on a day of the tax year (today when inside it, else its first or last day) and the pay group's currency.</summary>
    private async Task<(TaxRule? Rule, string Currency)> RuleAsync(Employment employment, int taxYear, CancellationToken ct)
    {
        var today = await applier.TodayAsync(employment.CompanyId, clock.UtcNow, ct).ConfigureAwait(false);
        var (rule, month, currency) = await classes.RuleOnAsync(employment, today, ct).ConfigureAwait(false);
        if (rule is null)
        {
            return (null, currency);
        }

        var start = PayPeriodRules.TaxYearStart(taxYear, month);
        var end = PayPeriodRules.TaxYearEnd(taxYear, month);
        var day = today < start ? start : today > end ? end : today;
        if (day != today)
        {
            (rule, _, currency) = await classes.RuleOnAsync(employment, day, ct).ConfigureAwait(false);
        }

        return (rule, currency);
    }

    private async Task<List<object>> ViewsAsync(List<TaxElection> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var years = await db.Set<TaxElectionYear>().AsNoTracking().Where(y => ids.Contains(y.ElectionId)).OrderBy(y => y.TaxYear).ToListAsync(ct).ConfigureAwait(false);
        var people = rows.Select(r => r.EmploymentId).Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => people.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);
        var maps = await (await fields.PlanAsync(TaxElectionYearAccess.Fields, TaxElectionAccess.Scope, "read", Source, ct).ConfigureAwait(false)).ResolveAsync(rows, Source, ct).ConfigureAwait(false);
        var shown = rows.Where((_, i) => maps[i].Of("taxable_income") >= FieldAccessLevel.ReadOnly).Select(r => r.Id).ToHashSet(); // person by person (S1.84b, R-2297)

        if (years.Count > 0 && rows.Any(r => shown.Contains(r.Id)))
        {
            await accessLog.RecordAsync(TaxElectionYearAccess.Fields.Resource, rows.Count == 1 ? rows[0].Id : null, ["taxable_income", "tax"], "view", years.Count, ct).ConfigureAwait(false);
        }

        return [.. rows.Select(r =>
        {
            var amounts = shown.Contains(r.Id);
            return (object)new
            {
                id = r.Id,
                companyId = r.CompanyId,
                employmentId = r.EmploymentId,
                employeeNo = numbers.GetValueOrDefault(r.EmploymentId),
                taxYear = r.TaxYear,
                kind = r.Kind,
                status = r.Status,
                currencyCode = r.CurrencyCode,
                fileIds = r.FileIds,
                note = r.Note,
                createdBy = r.CreatedBy,
                createdAt = r.CreatedAt,
                decidedBy = r.DecidedBy,
                decidedAt = r.DecidedAt,
                decisionReason = r.DecisionReason,
                canDecide = r.Status == TaxElections.Recorded && r.CreatedBy != actor.UserId,
                amountsShown = amounts,
                years = years.Where(y => y.ElectionId == r.Id).Select(y => new
                {
                    taxYear = y.TaxYear,
                    taxableIncome = amounts ? Money(y.TaxableIncome) : null,
                    tax = amounts && y.Tax is { } t ? Money(t) : null,
                }).ToList(),
            };
        })];
    }

    private static string Money(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);

    /// <summary>One transaction under the employment's tax lock (shared with declarations); lock and deadlock refusals become a conflict.</summary>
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
                if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done)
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
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(TaxElections.Exists);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PersonService.Refusal(pg);
        }
    }
}

/// <summary>
/// Evaluates and records the taxpayer class of one employment for the tax year of a day (S1.54d G12; CR-126 S1.54d detail d), in the caller's transaction: the tax rule in
/// force on the day must have a class test; the threshold comes from its rate table (the version the rule's table date picks); the expected annual salary is the
/// compensation in force on the day counted by the rule's taxable base (include adds, subtract takes off, exclude wins) times the pay group's periods of the tax year; the
/// other income is the verified amounts of the employee's declaration lines of the rule's other-income kinds for the tax year. Each call writes a new record with every
/// input (append-only), or answers the reason it could not (never a silent class).
/// </summary>
internal sealed class TaxpayerClassEvaluator(HrmDbContext db, IPolicyResolver policies, IClock clock)
{
    public async Task<(TaxRule? Rule, int StartMonth, string Currency)> RuleOnAsync(Employment employment, DateOnly day, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(employment);
        var group = await PayGroupAsync(employment.Id, day, ct).ConfigureAwait(false);
        var currency = group?.CurrencyCode ?? "XXX";
        var resolution = await policies.ResolveAsync(employment.Id, TaxRulePolicy.PolicyType, day, ct).ConfigureAwait(false);
        if (resolution?.Policy is not { } match)
        {
            return (null, group?.TaxYearStartMonth ?? 1, currency);
        }

        try
        {
            var rule = TaxRulePolicy.Read(match.Parameters);
            return (rule, rule.TaxYearStartMonth, currency);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return (null, group?.TaxYearStartMonth ?? 1, currency);
        }
    }

    public async Task<(TaxpayerClassRecord? Record, string? Problem)> EvaluateAsync(Employment employment, DateOnly day, string basis, Guid? declarationId, Guid actorId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(employment);
        var resolution = await policies.ResolveAsync(employment.Id, TaxRulePolicy.PolicyType, day, ct).ConfigureAwait(false);
        if (resolution?.Policy is not { } match)
        {
            return (null, TaxElections.NoRule);
        }

        TaxRule rule;
        try
        {
            rule = TaxRulePolicy.Read(match.Parameters);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return (null, TaxElections.NoRule);
        }

        if (rule.TaxpayerClass is not { } test)
        {
            return (null, TaxElections.NoClassTest);
        }

        var taxYear = TaxElections.TaxYearOf(day, rule.TaxYearStartMonth);
        var tableDay = rule.TableDate == TaxRulePolicy.TaxYearStart ? PayPeriodRules.TaxYearStart(taxYear, rule.TaxYearStartMonth) : day;
        var table = await StatutoryTableReader.InForceAsync(db, employment.CompanyId, test.ThresholdTable, tableDay, ct).ConfigureAwait(false);
        if (table is null || StatutoryTableValues.At(table.Table, 0m, StatutoryTableValues.Rate).Value is not { } threshold)
        {
            return (null, TaxElections.ThresholdMissing);
        }

        var group = await PayGroupAsync(employment.Id, day, ct).ConfigureAwait(false);
        if (group is null)
        {
            return (null, TaxElections.SalaryMissing);
        }

        var periods = await db.Set<PayPeriod>().AsNoTracking().CountAsync(p => p.PayGroupId == group.Id && p.TaxYear == taxYear, ct).ConfigureAwait(false);
        if (periods == 0 || await SalaryPerPeriodAsync(employment, rule, day, group.CurrencyCode, ct).ConfigureAwait(false) is not { } perPeriod)
        {
            return (null, TaxElections.SalaryMissing);
        }

        var salary = PayRounding.Internal(Math.Max(0m, perPeriod) * periods);
        var other = await (from d in db.Set<TaxDeclaration>().AsNoTracking()
                           join l in db.Set<TaxDeclarationLine>().AsNoTracking() on d.Id equals l.DeclarationId
                           where d.EmploymentId == employment.Id && d.TaxYear == taxYear && l.Status == "verified" && l.VerifiedAmount != null && test.OtherIncomeKinds.Contains(l.Kind)
                           select l.VerifiedAmount!.Value).SumAsync(ct).ConfigureAwait(false);
        var (classCode, share) = TaxElections.Classify(test, salary, other, threshold);

        // The latest record of the tax year is the one in force: records of one employment and year are strictly ordered by time, also when the clock has not moved since the
        // last one (a declaration decided in the same instant as the job's record).
        var now = clock.UtcNow;
        var last = await db.Set<TaxpayerClassRecord>().AsNoTracking().Where(r => r.EmploymentId == employment.Id && r.TaxYear == taxYear)
            .OrderByDescending(r => r.CreatedAt).Select(r => (DateTimeOffset?)r.CreatedAt).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (last is { } previous && now <= previous)
        {
            now = previous.AddTicks(10); // one microsecond, the column's precision
        }

        var record = new TaxpayerClassRecord
        {
            Id = Guid.CreateVersion7(now),
            CompanyId = employment.CompanyId,
            EmploymentId = employment.Id,
            TaxYear = taxYear,
            ClassCode = classCode,
            Basis = basis,
            SalaryIncome = salary,
            OtherIncome = other,
            CurrencyCode = group.CurrencyCode,
            SalaryShare = share,
            Threshold = threshold,
            Comparison = test.Comparison,
            PolicyVersionId = match.VersionId,
            DeclarationId = declarationId,
            CreatedAt = now,
            CreatedBy = actorId,
        };
        db.Add(record);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (record, null);
    }

    /// <summary>
    /// The expected taxable salary of one period (CR-126 S1.54d detail d, R-505; review S1.54d finding 3): the components of the compensation in force on the day, each
    /// at its fixed amount, counted by the rule's taxable base with the flags the component versions have on the day. A component of the compensation without a fixed
    /// amount (a percentage or formula) takes its own line of the latest final regular result that ended by the day; nothing else of that result counts (no bonus,
    /// one-time input, overtime or deduction is projected). Null when there is no compensation, or a taxable component has neither a fixed amount nor a paid line yet.
    /// </summary>
    private async Task<decimal?> SalaryPerPeriodAsync(Employment employment, TaxRule rule, DateOnly day, string currency, CancellationToken ct)
    {
        var assignment = await db.Set<CompensationAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employment.Id && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day))
            .OrderByDescending(a => a.ValidFrom).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (assignment is null || assignment.CurrencyCode != currency)
        {
            return null; // S1.75b (R-2066): a salary agreed in another currency is unknown here, never converted
        }

        List<(Guid Component, decimal? Amount)> lines = [.. (await db.Set<CompensationLine>().AsNoTracking().Where(l => l.AssignmentId == assignment.Id)
                .Select(l => new { l.ComponentId, l.Amount }).ToListAsync(ct).ConfigureAwait(false))
            .Select(l => (l.ComponentId, l.Amount))];
        if (lines.Any(l => l.Amount is null))
        {
            string[] final = ["locked", "paid", "posted", "closed"];
            var latest = await (from r in db.Set<PayResult>().AsNoTracking()
                                join run in db.Set<PayRun>().AsNoTracking() on r.PayRunId equals run.Id
                                join pp in db.Set<PayPeriod>().AsNoTracking() on r.PayPeriodId equals pp.Id
                                where r.EmploymentId == employment.Id && final.Contains(run.Status) && run.Kind == PayRunKinds.Regular && pp.EndDate <= day
                                      && !db.Set<PayResultReversal>().Any(v => v.ResultId == r.Id)
                                orderby pp.EndDate descending
                                select new { r.Id, pp.StartDate }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            var open = lines.Where(l => l.Amount is null).Select(l => l.Component).ToList();
            var paid = latest is null ? [] : (await db.Set<PayResultLine>().AsNoTracking()
                    .Where(l => l.ResultId == latest.Id && open.Contains(l.ComponentId)).Select(l => new { l.ComponentId, l.Amount, l.PeriodStart }).ToListAsync(ct).ConfigureAwait(false))
                .Where(l => l.PeriodStart is null || l.PeriodStart >= latest.StartDate) // arrears do not recur
                .GroupBy(l => l.ComponentId).ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
            lines = [.. lines.Select(l => l.Amount is null && paid.TryGetValue(l.Component, out var amount) ? (l.Component, (decimal?)amount) : l)];
        }

        var on = day;
        var components = lines.Select(l => l.Component).Distinct().ToList();
        var versions = await db.Set<PayComponentVersion>().AsNoTracking()
            .Where(v => components.Contains(v.ComponentId) && v.ValidFrom <= on && (v.ValidTo == null || v.ValidTo > on))
            .Select(v => new { v.ComponentId, v.ValidFrom, v.StatutoryFlags }).ToListAsync(ct).ConfigureAwait(false);
        var total = 0m;
        foreach (var (component, amount) in lines)
        {
            var flags = versions.Where(v => v.ComponentId == component).OrderByDescending(v => v.ValidFrom).Select(v =>
                v.StatutoryFlags.RootElement.ValueKind == JsonValueKind.Object
                    ? v.StatutoryFlags.RootElement.EnumerateObject().Where(f => f.Value.ValueKind == JsonValueKind.True).Select(f => f.Name).ToList()
                    : []).FirstOrDefault() ?? [];
            var sign = TaxCalculation.Sign(rule, flags);
            if (sign == 0)
            {
                continue;
            }

            if (amount is not { } value)
            {
                return null;
            }

            total += sign * value;
        }

        return total;
    }

    private async Task<PayGroup?> PayGroupAsync(Guid employmentId, DateOnly day, CancellationToken ct)
    {
        var groupId = await db.Set<EmploymentAssignment>().AsNoTracking()
            .Where(a => a.EmploymentId == employmentId && a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day))
            .OrderByDescending(a => a.ValidFrom).Select(a => a.PayGroupId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (groupId is null)
        {
            groupId = await db.Set<EmploymentAssignment>().AsNoTracking().Where(a => a.EmploymentId == employmentId && a.PayGroupId != null)
                .OrderByDescending(a => a.ValidFrom).Select(a => a.PayGroupId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        }

        return groupId is { } id ? await db.Set<PayGroup>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct).ConfigureAwait(false) : null;
    }
}

/// <summary>
/// Proof files of tax elections (owner type <c>hrm.tax_elections</c>, owner id the employment): a reader of elections in scope reads them when they record or verify elections of that company or their role shows
/// personal fields of one (S1.84a, R-2280; sensitive: downloads are in the
/// access log); a holder of the record permission in scope adds them. The employee does not file their own here (payroll records the written election).
/// </summary>
internal sealed class TaxElectionFileOwner(HrmDbContext db, IPermissionChecker permissions, IDataScopeFilter scope, IFieldAccess fields, ICallerAccess caller) : IAttachmentOwner, IDeviceGatedAttachmentOwner
{
    public string OwnerType => TaxElections.OwnerType;

    /// <summary>The proof of an election states the income of earlier years (S1.76b, FR-HRM-MSEC-09, R-2318).</summary>
    public string DeviceFunction => "hrm.payslip.view";

    public async Task<AttachmentOwnerAccess?> AccessAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var e = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == ownerId, cancellationToken).ConfigureAwait(false);
        if (e is null)
        {
            return null;
        }

        var probe = new TaxElection { CompanyId = e.CompanyId, EmploymentId = e.Id, Kind = string.Empty, CurrencyCode = string.Empty, Status = string.Empty };
        var inScope = await scope.AllowsAsync(probe, TaxElectionAccess.Scope, "read", new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
        var write = inScope && await caller.CoversCompanyAsync(TaxElectionPermissions.Record, e.CompanyId, cancellationToken).ConfigureAwait(false); // both rights as the actions ask them (review S1.84 M1)
        var read = inScope && await permissions.HasPermissionAsync(TaxElectionPermissions.Read, cancellationToken).ConfigureAwait(false)
            && (write || await caller.CoversCompanyAsync(TaxPermissions.Verify, e.CompanyId, cancellationToken).ConfigureAwait(false)
                || await Documents.RecordFileRules.ShownAsync(fields, Documents.RecordFileRules.TaxElections, TaxElectionAccess.Scope, "read", probe, cancellationToken).ConfigureAwait(false));
        return new AttachmentOwnerAccess(e.CompanyId, read, write, read);
    }
}
