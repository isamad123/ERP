using System.Net;
using Erp.IntegrationTests.Access;
using Erp.IntegrationTests.Employments;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Compensation;

/// <summary>
/// Salary bands and the compa-ratio report (slice S1.44a Build item 1) through the real API pipeline, the real access engine and a real PostgreSQL:
/// FR-HRM-CMP-01 (compa-ratio and range penetration match hand-computed values; a grade with no band is reported, not guessed), POS-06, GHR-06 (salary class) and
/// the effective-dated change (a later range ends the earlier one).
/// </summary>
[Collection(TenancyGroup.Name)]
public sealed class BandTests(TenancyFixture fx) : IAsyncLifetime
{
    private const string Employments = "/api/hrm/employments";
    private AccessHarness _h = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeZoneInfo Karachi = TimeZoneInfo.FindSystemTimeZoneById("Asia/Karachi");

    private DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_h.Clock.UtcNow, Karachi).DateTime);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static string Code(string prefix) => prefix + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

    public async ValueTask InitializeAsync()
    {
        _h = await AccessHarness.ForAsync(fx);
        _h.Clock.Reset();
        await ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] Permissions =
    [
        "hrm.pay_components.read", "hrm.pay_components.create", "hrm.pay_components.update", "hrm.pay_component_versions.read",
        "hrm.salary_structures.read", "hrm.salary_structures.create", "hrm.salary_structures.update", "hrm.salary_structure_components.read", "hrm.salary_structure_components.update",
        "hrm.compensation_assignments.read", "hrm.compensation_assignments.create", "hrm.compensation_lines.read", "hrm.compensation_lines.create", "hrm.pay.compensation.read",
        "hrm.employments.read", "hrm.employment_assignments.read", "hrm.salary_bands.read", "hrm.comp.bands.read", "hrm.salary_bands.create", "aud.history.view",
    ];

    private sealed record Rig(Guid Company, (Guid OrgUnit, Guid Branch) Place, Guid Officer, Guid Hr, Guid Plain, Guid Basic, Guid Structure);

    private async Task SettingAsync(Guid admin, Guid second, Guid company, string key, object value)
    {
        var held = await _h.PutAsync(admin, "/api/cfg/settings/" + key, new { layer = "company", scopeId = company, value, reason = "test" }, Ct);
        Assert.True(held.Status == HttpStatusCode.Accepted, held.Body);
        Assert.Equal(HttpStatusCode.OK, (await _h.PostAsync(second, $"/api/iam/maker-checker-requests/{held.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct)).Status);
    }

    private async Task<Rig> RigAsync()
    {
        var company = await _h.CompanyAsync(Ct);
        var tenantA = await _h.UserAsync(Ct, null, "tenant_admin");
        var tenantB = await _h.UserAsync(Ct, null, "tenant_admin");
        await SettingAsync(tenantA, tenantB, company, "hrm.employment_events.approval_kinds", Array.Empty<string>());
        await SettingAsync(tenantA, tenantB, company, "hrm.pay.change_approval", false);
        var officer = await _h.UserAsync(Ct);
        await _h.AssignAsync(officer, await _h.RoleAsync(Ct, Permissions, [("*", "all")], [("*", "class:salary", "editable")]), null, Today.AddDays(-1), null, Ct);
        var plain = await _h.UserAsync(Ct);
        await _h.AssignAsync(plain, await _h.RoleAsync(Ct, Permissions, [("*", "all")]), null, Today.AddDays(-1), null, Ct); // the same permissions, no salary field class
        var hr = await _h.UserAsync(Ct, null, "hr_admin");
        var basic = await _h.PostAsync(officer, "/api/hrm/pay-components", new
        {
            companyId = company, code = Code("B"), nameI18n = new { en = "Basic", ur = "بنیادی" }, kind = "earning", payslipOrder = 1, isRecurring = true,
            version = new { validFrom = Iso(Today.AddYears(-2)), method = "fixed", proRataRule = "none", statutoryFlags = new { } },
        }, Ct);
        Assert.True(basic.Status == HttpStatusCode.Created, basic.Body);
        var basicId = basic.Json.GetProperty("id").GetGuid();
        var structure = await _h.PostAsync(officer, "/api/hrm/salary-structures", new { companyId = company, code = Code("S"), nameI18n = new { en = "Structure", ur = "ڈھانچہ" } }, Ct);
        var structureId = structure.Json.GetProperty("id").GetGuid();
        var set = await _h.PutAsync(officer, "/api/hrm/salary-structures/" + structureId, new
        {
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, structureId),
            components = new { validFrom = Iso(Today.AddYears(-1)), items = new[] { new { componentId = basicId, evaluationOrder = 1, defaultAmount = (decimal?)null, defaultPercent = (decimal?)null, isMandatory = true } } },
        }, Ct);
        Assert.True(set.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, set.Body);
        return new Rig(company, await _h.PlaceAsync(company, Ct), officer, hr, plain, basicId, structureId);
    }

    private async Task<Guid> GradeAsync(Rig rig)
    {
        var made = await _h.PostAsync(rig.Hr, "/api/hrm/grades", new { companyId = rig.Company, code = Code("G"), nameI18n = new { en = "Grade" }, rank = 3, defaults = new { } }, Ct);
        Assert.True(made.Status == HttpStatusCode.Created, made.Body);
        return made.Json.GetProperty("id").GetGuid();
    }

    private async Task<Guid> HireAsync(Rig rig, Guid? grade, decimal? pay)
    {
        var person = (Guid)(await _h.RowAsync("hrm.persons", Guid.Empty, null, Ct))["id"]!;
        var hired = await _h.PostAsync(rig.Hr, Employments, new
        {
            personId = person, companyId = rig.Company, employeeType = "permanent", joiningDate = Iso(Today.AddDays(-400)),
            assignment = new { orgUnitId = rig.Place.OrgUnit, branchId = rig.Place.Branch, title = "Analyst", gradeId = grade },
        }, Ct);
        Assert.True(hired.Status == HttpStatusCode.Created, hired.Body);
        var employment = hired.Json.GetProperty("id").GetGuid();
        if (pay is { } amount)
        {
            var done = await _h.PostAsync(rig.Officer, $"{Employments}/{employment}/compensation", new
            {
                structureId = rig.Structure, validFrom = Iso(Today.AddDays(-300)), reasonCode = "initial_pay", lines = new[] { new { componentId = rig.Basic, amount } },
            }, Ct);
            Assert.True(done.Status == HttpStatusCode.Created, done.Body);
        }

        return employment;
    }

    private async Task<Answer> BandAsync(Rig rig, Guid grade, decimal min, decimal mid, decimal max, DateOnly from) =>
        await _h.PostAsync(rig.Officer, "/api/hrm/comp/bands", new { companyId = rig.Company, gradeId = grade, minimum = min, midpoint = mid, maximum = max, validFrom = Iso(from) }, Ct);

    private static System.Text.Json.JsonElement Row(Answer report, Guid employment) =>
        report.Json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("employmentId").GetGuid() == employment);

    [Fact]
    public async Task FR_HRM_CMP_01_compa_ratio_and_range_penetration_match_hand_computed_values_and_a_grade_without_a_band_is_reported_not_guessed()
    {
        var rig = await RigAsync();
        var graded = await GradeAsync(rig);
        var unbanded = await GradeAsync(rig);
        var firstBand = await BandAsync(rig, graded, 100_000m, 150_000m, 200_000m, Today.AddYears(-1));
        Assert.True(firstBand.Status == HttpStatusCode.Created, firstBand.Body);
        var middle = await HireAsync(rig, graded, 150_000m);
        var low = await HireAsync(rig, graded, 80_000m);
        var high = await HireAsync(rig, graded, 230_000m);
        var noBand = await HireAsync(rig, unbanded, 120_000m);
        var noPay = await HireAsync(rig, graded, null);

        var report = await _h.GetAsync(rig.Officer, $"/api/hrm/comp/band-report?companyId={rig.Company}&basisComponentId={rig.Basic}", Ct);
        Assert.True(report.Status == HttpStatusCode.OK, report.Body);
        Assert.Equal("inside", Row(report, middle).GetProperty("status").GetString());
        Assert.Equal(1.0000m, Row(report, middle).GetProperty("compaRatio").GetDecimal());
        Assert.Equal(0.5m, Row(report, middle).GetProperty("rangePenetration").GetDecimal());
        Assert.Equal("below", Row(report, low).GetProperty("status").GetString());
        Assert.Equal(0.5333m, Row(report, low).GetProperty("compaRatio").GetDecimal());
        Assert.Equal(-0.2m, Row(report, low).GetProperty("rangePenetration").GetDecimal());
        Assert.Equal("above", Row(report, high).GetProperty("status").GetString());
        Assert.Equal(1.3m, Row(report, high).GetProperty("rangePenetration").GetDecimal());
        Assert.Equal("no_band", Row(report, noBand).GetProperty("status").GetString());
        Assert.False(Row(report, noBand).TryGetProperty("compaRatio", out _), "no figure is guessed for a grade without a band");
        Assert.Equal("no_salary", Row(report, noPay).GetProperty("status").GetString());
        Assert.True(report.Json.GetProperty("summary").GetProperty("noBand").GetInt32() >= 1);

        var bands = await _h.GetAsync(rig.Officer, $"/api/hrm/comp/bands?companyId={rig.Company}", Ct);
        Assert.True(bands.Status == HttpStatusCode.OK, bands.Body);
        Assert.Contains(bands.Json.GetProperty("gradesWithoutBand").EnumerateArray(), g => g.GetProperty("id").GetGuid() == unbanded);
        Assert.DoesNotContain(bands.Json.GetProperty("gradesWithoutBand").EnumerateArray(), g => g.GetProperty("id").GetGuid() == graded);

        // S1.97 (R-2941): whoever keeps the ranges without a right to the list of grades is told their names by the answer. The shipped payroll manager reads the grades since G1 (R-3261), so a role of
        // its own is asked here; the manager gets the same names.
        var manager = await _h.UserAsync(Ct, null, "payroll_manager");
        Assert.Equal(HttpStatusCode.OK, (await _h.GetAsync(manager, $"/api/hrm/grades?companyId={rig.Company}", Ct)).Status);
        var keeper = await _h.UserAsync(Ct);
        await _h.AssignAsync(keeper, await _h.RoleAsync(Ct, ["hrm.comp.bands.read", "hrm.salary_bands.read"], [("*", "all")], [("*", "class:salary", "read_only")]), null, Today.AddDays(-1), null, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(keeper, $"/api/hrm/grades?companyId={rig.Company}", Ct)).Status);
        foreach (var person in new[] { manager, keeper })
        {
            Assert.Contains("Grade", (await _h.GetAsync(person, $"/api/hrm/comp/bands?companyId={rig.Company}", Ct)).Json.GetProperty("bands").EnumerateArray().Single(b => b.GetProperty("gradeId").GetGuid() == graded).GetProperty("gradeName").GetProperty("en").GetString()!, StringComparison.Ordinal);
        }

        var named = await _h.GetAsync(manager, $"/api/hrm/comp/bands?companyId={rig.Company}", Ct);
        Assert.Equal("Grade", named.Json.GetProperty("bands").EnumerateArray().Single(b => b.GetProperty("gradeId").GetGuid() == graded).GetProperty("gradeName").GetProperty("en").GetString());
        Assert.Equal("Grade", named.Json.GetProperty("gradesWithoutBand").EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == unbanded).GetProperty("name").GetProperty("en").GetString());
        var later = await _h.PostAsync(manager, "/api/hrm/comp/bands", new { companyId = rig.Company, gradeId = unbanded, currencyCode = "PKR", minimum = 1.5m, midpoint = 2.25m, maximum = 3.1234m, validFrom = Iso(Today.AddDays(30)) }, Ct);
        Assert.True(later.Status == HttpStatusCode.Created, later.Body); // a range that starts later
        var coming = await _h.GetAsync(manager, $"/api/hrm/salary-bands?companyId={rig.Company}", Ct);
        Assert.Contains(coming.Json.GetProperty("items").EnumerateArray(), b => b.GetProperty("gradeId").GetGuid() == unbanded && b.GetProperty("maximum").GetDecimal() == 3.1234m);
    }

    private static readonly string[] Range = ["minimum", "midpoint", "maximum"];

    [Fact]
    public async Task GHR_06_without_the_salary_field_class_the_report_is_refused_and_a_person_without_the_permission_sees_nothing()
    {
        var rig = await RigAsync();
        var grade = await GradeAsync(rig);
        Assert.Equal(HttpStatusCode.Created, (await BandAsync(rig, grade, 100m, 150m, 200m, Today.AddYears(-1))).Status);
        var report = await _h.GetAsync(rig.Plain, $"/api/hrm/comp/band-report?companyId={rig.Company}&basisComponentId={rig.Basic}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, report.Status); // pay against a range is salary class: the amounts are hidden from this caller
        var masked = await _h.MaskedAsync(rig.Plain, Ct); // S1.93 (R-2840): a masked amount is not shown either
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(masked, $"/api/hrm/comp/band-report?companyId={rig.Company}&basisComponentId={rig.Basic}", Ct)).Status);
        var onlyMasked = await _h.UserAsync(Ct); // the range itself is policy data without a class: a role may still mask it
        await _h.AssignAsync(onlyMasked, await _h.RoleAsync(Ct, ["hrm.comp.bands.read", "hrm.salary_bands.read"], [("*", "all")], [.. Range.Select(f => ("hrm.salary_bands", f, "masked"))]), null, Today.AddDays(-1), null, Ct);
        var bands = await _h.GetAsync(onlyMasked, $"/api/hrm/comp/bands?companyId={rig.Company}", Ct);
        Assert.True(bands.Status == HttpStatusCode.OK, bands.Body);
        Assert.DoesNotContain("midpoint", bands.Body, StringComparison.OrdinalIgnoreCase);

        // R-3093: the report shows a range by the same rules; one hidden amount takes the whole range and both ratios with it.
        var person = await HireAsync(rig, grade, 180m);
        foreach (var (field, level) in new[] { ("minimum", "masked"), ("midpoint", "hidden"), ("maximum", "hidden") })
        {
            var without = await _h.UserAsync(Ct);
            await _h.AssignAsync(without, await _h.RoleAsync(Ct, Permissions, [("*", "all")], [("*", "class:salary", "read_only"), ("hrm.salary_bands", field, level)]), null, Today.AddDays(-1), null, Ct);
            var row = Row(await _h.GetAsync(without, $"/api/hrm/comp/band-report?companyId={rig.Company}&basisComponentId={rig.Basic}", Ct), person);
            Assert.Equal(180m, row.GetProperty("salary").GetDecimal());
            foreach (var name in new[] { "minimum", "midpoint", "maximum", "compaRatio", "rangePenetration" })
            {
                Assert.False(row.TryGetProperty(name, out _), $"{field} {level}: {name}");
            }
        }

        var whole = Row(await _h.GetAsync(rig.Officer, $"/api/hrm/comp/band-report?companyId={rig.Company}&basisComponentId={rig.Basic}", Ct), person);
        Assert.Equal((100m, 1.2m), (whole.GetProperty("minimum").GetDecimal(), whole.GetProperty("compaRatio").GetDecimal()));
        var nobody = await _h.UserAsync(Ct);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"/api/hrm/comp/bands?companyId={rig.Company}", Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.PostAsync(nobody, "/api/hrm/comp/bands", new { companyId = rig.Company, gradeId = grade, minimum = 1m, midpoint = 2m, maximum = 3m, validFrom = Iso(Today) }, Ct)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await _h.GetAsync(nobody, $"/api/hrm/comp/band-report?companyId={rig.Company}&basisComponentId={rig.Basic}", Ct)).Status);
    }

    [Fact]
    public async Task FR_HRM_CMP_01_a_later_range_ends_the_earlier_one_and_a_range_out_of_order_is_refused()
    {
        var rig = await RigAsync();
        var grade = await GradeAsync(rig);
        Assert.Equal(HttpStatusCode.Created, (await BandAsync(rig, grade, 100m, 150m, 200m, Today.AddYears(-1))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await BandAsync(rig, grade, 100m, 90m, 200m, Today)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await BandAsync(rig, grade, 100m, 150m, 200m, Today.AddYears(-2))).Status);
        Assert.Equal(HttpStatusCode.Created, (await BandAsync(rig, grade, 110m, 165m, 220m, Today.AddDays(-10))).Status);
        var now = await _h.GetAsync(rig.Officer, $"/api/hrm/comp/bands?companyId={rig.Company}", Ct);
        Assert.Equal(165m, now.Json.GetProperty("bands").EnumerateArray().Single(b => b.GetProperty("gradeId").GetGuid() == grade).GetProperty("midpoint").GetDecimal());
        var before = await _h.GetAsync(rig.Officer, $"/api/hrm/comp/bands?companyId={rig.Company}&asOf={Iso(Today.AddDays(-20))}", Ct);
        Assert.Equal(150m, before.Json.GetProperty("bands").EnumerateArray().Single(b => b.GetProperty("gradeId").GetGuid() == grade).GetProperty("midpoint").GetDecimal());
        Assert.Equal(1, await _h.ScalarAsync<int>("select count(*)::int from hrm.salary_bands where grade_id = $1 and valid_to is null", Ct, grade));
    }
}
