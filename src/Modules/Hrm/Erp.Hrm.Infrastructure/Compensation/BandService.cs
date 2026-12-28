using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Compensation;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Contracts.Compensation;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Hrm.Infrastructure.Policies;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Compensation;

/// <summary>
/// Salary bands (slice S1.44a Build item 1; FR-HRM-CMP-01, POS-06, GHR-06): a pay range per grade and currency from a date, and the report that places each person's pay
/// against it. A band is policy data (CR-018: no field class); reading needs <c>hrm.comp.bands.read</c>, writing <c>hrm.salary_bands.create</c> and edit access to the three amounts. The report is salary-class (GHR-06). The generated writes of
/// <c>hrm.salary_bands</c> are closed: a later range is a new row and ends the earlier one on that date, never an edit. The report works in decimal, covers only people in the
/// caller's data scope, names a person with no band or no pay (never guessed) and is access-logged. No range or rate is coded or shipped (AS-4).
/// </summary>
internal sealed class BandService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    EmploymentApplier applier,
    ISensitiveAccessLog accessLog) : IBandService
{
    public const string GradeUnknown = "errors.hrm.comp.grade_unknown";
    public const string NotLater = "errors.hrm.comp.band_not_later";
    public const string CurrencyUnknown = "errors.hrm.comp.currency_unknown";
    public const string ComponentUnknown = "errors.hrm.comp.component_unknown";
    public const string NoSalaryAccess = "errors.hrm.comp.salary_class_required";

    private static readonly string[] RangeFields = ["minimum", "midpoint", "maximum"];

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(Guid companyId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.BandsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var day = asOf ?? await applier.TodayAsync(companyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var probe = new SalaryBand { CompanyId = companyId, CurrencyCode = string.Empty };
        if (!await scope.AllowsActionAsync(probe, SalaryBandAccess.Scope, CompensationPermissions.BandsRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var bands = await db.Set<SalaryBand>().AsNoTracking()
            .Where(b => b.CompanyId == companyId && b.ValidFrom <= day && (b.ValidTo == null || b.ValidTo > day)).OrderBy(b => b.GradeId).ThenBy(b => b.CurrencyCode)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        // S1.97 (R-2941): the answer names its grades, because whoever keeps the ranges (payroll) holds no right to the list of grades; a range of a grade no longer used keeps its name.
        var allGrades = await db.Set<Grade>().AsNoTracking().Where(g => g.CompanyId == companyId).OrderBy(g => g.Rank).ThenBy(g => g.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var gradeOf = allGrades.ToDictionary(g => g.Id);
        var grades = allGrades.Where(g => g.IsActive && !g.IsDeleted).ToList();
        var plan = await fields.PlanAsync(SalaryBandAccess.Fields, SalaryBandAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(bands, Source, cancellationToken).ConfigureAwait(false);
        var rows = new List<Dictionary<string, object?>>();
        for (var i = 0; i < bands.Count; i++)
        {
            var b = bands[i];
            var row = new Dictionary<string, object?>(StringComparer.Ordinal) { ["id"] = b.Id, ["gradeId"] = b.GradeId, ["currencyCode"] = b.CurrencyCode, ["validFrom"] = b.ValidFrom, ["validTo"] = b.ValidTo };
            if (gradeOf.TryGetValue(b.GradeId, out var grade)) { row["gradeCode"] = grade.Code; row["gradeName"] = PolicyAttributeReader.Names(grade.NameI18n); }
            if (access[i].Shows("minimum")) { row["minimum"] = b.Minimum; }
            if (access[i].Shows("midpoint")) { row["midpoint"] = b.Midpoint; }
            if (access[i].Shows("maximum")) { row["maximum"] = b.Maximum; }
            rows.Add(row);
        }

        var withBand = bands.Select(b => b.GradeId).ToHashSet();
        var gradesWithoutBand = grades.Where(g => !withBand.Contains(g.Id)).Select(g => new { id = g.Id, code = g.Code, name = PolicyAttributeReader.Names(g.NameI18n) }).ToList();
        if (rows.Count > 0)
        {
            await accessLog.RecordAsync("hrm.salary_bands", companyId, ["minimum", "midpoint", "maximum"], "view", rows.Count, cancellationToken).ConfigureAwait(false);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { companyId, asOf = day, bands = rows, gradesWithoutBand });
    }

    public async Task<PeopleResult> SetAsync(BandRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await permissions.HasPermissionAsync(CompensationPermissions.BandsManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request.CompanyId is null) { errors["companyId"] = [PersonService.Required]; }
        if (request.GradeId is null) { errors["gradeId"] = [PersonService.Required]; }
        if (request.Minimum is null) { errors["minimum"] = [PersonService.Required]; }
        if (request.Midpoint is null) { errors["midpoint"] = [PersonService.Required]; }
        if (request.Maximum is null) { errors["maximum"] = [PersonService.Required]; }
        if (request.ValidFrom is null) { errors["validFrom"] = [PersonService.Required]; }
        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        var company = request.CompanyId!.Value;
        var min = Money(request.Minimum!.Value);
        var mid = Money(request.Midpoint!.Value);
        var max = Money(request.Maximum!.Value);
        if (BandRules.Check(min, mid, max) is { } bad)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["minimum"] = [bad] });
        }

        var probe = new SalaryBand { CompanyId = company, CurrencyCode = string.Empty };
        if (!await scope.AllowsAsync(probe, SalaryBandAccess.Scope, "create", Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden(AccessDeniedException.OutOfScope);
        }

        var map = await fields.ForAsync(SalaryBandAccess.Fields, "create", company, cancellationToken).ConfigureAwait(false);
        if (RangeFields.Where(k => !map.CanEdit(k)).ToList() is { Count: > 0 } denied)
        {
            return new PeopleResult(PeopleOutcome.Invalid, FieldShaping.NotEditable, FieldErrors: denied.ToDictionary(f => f, _ => new[] { FieldShaping.NotEditable }, StringComparer.Ordinal));
        }

        var grade = await db.Set<Grade>().AsNoTracking().FirstOrDefaultAsync(g => g.Id == request.GradeId && g.CompanyId == company, cancellationToken).ConfigureAwait(false);
        if (grade is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["gradeId"] = [GradeUnknown] });
        }

        var companyCurrency = (await db.Database.SqlQuery<string>($"select base_currency_code::text as \"Value\" from org.companies where id = {company}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (companyCurrency is null)
        {
            return PeopleResult.NotFound;
        }

        var currency = string.IsNullOrWhiteSpace(request.CurrencyCode) ? companyCurrency : request.CurrencyCode.Trim().ToUpperInvariant();
        var known = (await db.Database.SqlQuery<int>($"select count(*)::int as \"Value\" from ref.currencies where code = {currency}").ToListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        if (known == 0)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["currencyCode"] = [CurrencyUnknown] });
        }

        var from = request.ValidFrom!.Value;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"hrm.salary_bands:" + grade.Id + currency}, 0))", cancellationToken).ConfigureAwait(false);
            var open = await db.Set<SalaryBand>().Where(b => b.GradeId == grade.Id && b.CurrencyCode == currency && b.ValidTo == null).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var later = await db.Set<SalaryBand>().AnyAsync(b => b.GradeId == grade.Id && b.CurrencyCode == currency && b.ValidFrom >= from, cancellationToken).ConfigureAwait(false);
            if (later)
            {
                await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["validFrom"] = [NotLater] });
            }

            var now = clock.UtcNow;
            if (open is not null)
            {
                open.ValidTo = from;
                EmploymentApplier.Bump(open, now, actor.UserId);
            }

            var row = new SalaryBand
            {
                Id = Guid.CreateVersion7(now), CompanyId = company, GradeId = grade.Id, CurrencyCode = currency, Minimum = min, Midpoint = mid, Maximum = max, ValidFrom = from,
                CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId, RowVersion = 1,
            };
            db.Set<SalaryBand>().Add(row);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: new { id = row.Id, gradeId = row.GradeId, currencyCode = currency, validFrom = from });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(pg.ConstraintName ?? "errors.data.conflict");
        }
    }

    public async Task<PeopleResult> ReportAsync(Guid companyId, Guid basisComponentId, DateOnly? asOf, Guid? gradeId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(CompensationPermissions.BandsRead, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(PayPermissions.CompensationRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var probe = new SalaryBand { CompanyId = companyId, CurrencyCode = string.Empty };
        if (!await scope.AllowsActionAsync(probe, SalaryBandAccess.Scope, CompensationPermissions.BandsRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var component = await db.Set<PayComponent>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == basisComponentId && c.CompanyId == companyId, cancellationToken).ConfigureAwait(false);
        if (component is null)
        {
            return PeopleResult.NotFound; // a component of another customer or company is not found, never described (tenant-isolation suite)
        }

        // Salary-class: the report is pay against a range, so the caller needs the field class of the amounts (GHR-06); the ranges themselves are policy data (CR-018).
        var lineMap = await fields.ForAsync(CompensationLineAccess.Fields, "read", companyId, cancellationToken).ConfigureAwait(false);
        if (!lineMap.Shows("amount"))
        {
            return PeopleResult.Forbidden(NoSalaryAccess);
        }

        var day = asOf ?? await applier.TodayAsync(companyId, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        var employments = await scope.ApplyAsync(db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == companyId), EmploymentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        // People whose pay the caller may read, as in the allowance report (S1.84b, R-2297).
        employments = (await scope.ApplyActionAsync(employments, EmploymentAccess.Scope, PayPermissions.CompensationRead, Source, cancellationToken).ConfigureAwait(false))
            .Where((await fields.PlanAsync(CompensationLineAccess.Fields, EmploymentAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false)).RowsWhere("amount", FieldAccessLevel.ReadOnly));
        var people = await (from e in employments
                            join a in db.Set<EmploymentAssignment>().AsNoTracking() on e.Id equals a.EmploymentId
                            where a.ValidFrom <= day && (a.ValidTo == null || a.ValidTo > day) && (gradeId == null || a.GradeId == gradeId)
                                  && (e.Status == "active" || e.Status == "on_notice")
                            orderby e.EmployeeNo
                            select new { e.Id, e.EmployeeNo, a.GradeId }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = people.Select(p => p.Id).ToList();
        var pay = await (from c in db.Set<CompensationAssignment>().AsNoTracking()
                         join l in db.Set<CompensationLine>().AsNoTracking() on c.Id equals l.AssignmentId
                         where ids.Contains(c.EmploymentId) && c.ValidFrom <= day && (c.ValidTo == null || c.ValidTo > day) && l.ComponentId == basisComponentId
                         select new { c.EmploymentId, c.CurrencyCode, l.Amount }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var bands = await db.Set<SalaryBand>().AsNoTracking().Where(b => b.CompanyId == companyId && b.ValidFrom <= day && (b.ValidTo == null || b.ValidTo > day)).ToListAsync(cancellationToken).ConfigureAwait(false);
        // R-3093: the range by its own field rules, as in the list of bands; either ratio gives the range away, so they go with it.
        var plan = await fields.PlanAsync(SalaryBandAccess.Fields, SalaryBandAccess.Scope, "read", Source, cancellationToken).ConfigureAwait(false);
        var access = await plan.ResolveAsync(bands, Source, cancellationToken).ConfigureAwait(false);
        var shown = bands.Where((_, i) => access[i].Shows("minimum") && access[i].Shows("midpoint") && access[i].Shows("maximum")).Select(b => b.Id).ToHashSet();

        var rows = new List<Dictionary<string, object?>>();
        foreach (var p in people)
        {
            var line = pay.FirstOrDefault(x => x.EmploymentId == p.Id);
            var row = new Dictionary<string, object?>(StringComparer.Ordinal) { ["employmentId"] = p.Id, ["employeeNo"] = p.EmployeeNo, ["gradeId"] = p.GradeId };
            if (line?.Amount is not { } salary)
            {
                row["status"] = "no_salary";
            }
            else if (p.GradeId is null || bands.FirstOrDefault(b => b.GradeId == p.GradeId && b.CurrencyCode == line.CurrencyCode) is not { } band)
            {
                row["status"] = "no_band";
                row["currencyCode"] = line.CurrencyCode;
                row["salary"] = salary;
            }
            else
            {
                row["status"] = BandRules.Position(salary, band.Minimum, band.Maximum);
                row["currencyCode"] = line.CurrencyCode;
                row["salary"] = salary;
                if (shown.Contains(band.Id))
                {
                    row["minimum"] = band.Minimum;
                    row["midpoint"] = band.Midpoint;
                    row["maximum"] = band.Maximum;
                    row["compaRatio"] = BandRules.CompaRatio(salary, band.Midpoint);
                    row["rangePenetration"] = BandRules.RangePenetration(salary, band.Minimum, band.Maximum);
                }
            }

            rows.Add(row);
        }

        await accessLog.RecordAsync("hrm.salary_bands", companyId, ["compa_ratio", "range_penetration", "salary"], "view", rows.Count, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            companyId, asOf = day, basisComponentId, basisComponentCode = component.Code, rows,
            summary = new { total = rows.Count, below = rows.Count(r => (string?)r["status"] == BandRules.Below), inside = rows.Count(r => (string?)r["status"] == BandRules.Inside), above = rows.Count(r => (string?)r["status"] == BandRules.Above), noBand = rows.Count(r => (string?)r["status"] == "no_band"), noSalary = rows.Count(r => (string?)r["status"] == "no_salary") },
        });
    }

    private static decimal Money(decimal v) => decimal.Round(v, 4, MidpointRounding.AwayFromZero);
}
