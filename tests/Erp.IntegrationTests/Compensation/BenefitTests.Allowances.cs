using System.Net;
using System.Text.Json;
using Erp.IntegrationTests.Web;

namespace Erp.IntegrationTests.Compensation;

/// <summary>Part G29 (lines B131 and A31; R-3938, R-3933): the allowance report reads the whole agreed salary, and one's own benefit claims are read by their person.</summary>
public sealed partial class BenefitTests
{
    [Fact]
    [Trait("Requirement", "FR-HRM-CMP-03")]
    public async Task G29_B131_FR_HRM_CMP_03_the_allowance_report_reads_the_structure_too_and_leaves_out_what_is_said_to_be_no_allowance()
    {
        var rig = await RigAsync();
        async Task<Guid> PartAsync(string method, int order, Guid[]? bases = null, string? formula = null)
        {
            var made = await _h.PostAsync(rig.Officer, "/api/hrm/pay-components", new
            {
                companyId = rig.Company, code = Code("P" + order), nameI18n = new { en = "Part " + order, ur = "حصہ " + order }, kind = "earning", payslipOrder = order,
                version = new { validFrom = Iso(Today.AddYears(-1)), method, proRataRule = "none", statutoryFlags = new { }, baseComponentIds = bases ?? [], formula },
            }, Ct);
            Assert.True(made.Status == HttpStatusCode.Created, made.Body);
            Assert.Equal(JsonValueKind.Null, made.Json.GetProperty("allowance").ValueKind); // nobody has said so yet
            return made.Json.GetProperty("id").GetGuid();
        }

        var (house, fuel, shift) = (await PartAsync("percent_of", 4, [rig.Basic]), await PartAsync("fixed", 5), await PartAsync("formula", 6, formula: "$worked_days * 10"));
        var structure = await _h.PostAsync(rig.Officer, "/api/hrm/salary-structures", new { companyId = rig.Company, code = Code("S"), nameI18n = new { en = "Whole salary", ur = "پوری تنخواہ" } }, Ct);
        Assert.True(structure.Status == HttpStatusCode.Created, structure.Body);
        rig = rig with { Structure = structure.Json.GetProperty("id").GetGuid() };
        var set = await _h.PutAsync(rig.Officer, "/api/hrm/salary-structures/" + rig.Structure, new
        {
            rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.salary_structures where id = $1", Ct, rig.Structure),
            components = new
            {
                validFrom = Iso(Today.AddDays(-320)),
                items = new object[]
                {
                    new { componentId = rig.Basic, evaluationOrder = 1, isMandatory = true }, new { componentId = rig.Allowance, evaluationOrder = 2, isMandatory = false },
                    new { componentId = house, evaluationOrder = 3, defaultPercent = 45m, isMandatory = false }, new { componentId = fuel, evaluationOrder = 4, defaultAmount = 7_000m, isMandatory = false },
                    new { componentId = shift, evaluationOrder = 5, isMandatory = false },
                },
            },
        }, Ct);
        Assert.True(set.Status is HttpStatusCode.OK or HttpStatusCode.Accepted, set.Body);
        var person = await HireAsync(rig, basic: 100_001m, allowance: 5_000m);
        var url = $"/api/hrm/comp/allowance-report?companyId={rig.Company}";

        // House rent by the structure's share (45 percent of 100,001 = 45,000.45), fuel by its amount, the personal amount, and the part each period decides, without a figure. The basic salary stands there until somebody decides.
        var all = await _h.GetAsync(rig.Officer, url, Ct);
        Assert.True(all.Status == HttpStatusCode.OK, all.Body);
        var rows = all.Json.GetProperty("rows").EnumerateArray().Where(r => r.GetProperty("employmentId").GetGuid() == person).ToDictionary(r => r.GetProperty("componentId").GetGuid());
        Assert.Equal(new[] { rig.Basic, rig.Allowance, house, fuel, shift }.Order(), rows.Keys.Order());
        Assert.Equal((45_000.45m, 45m), (rows[house].GetProperty("amount").GetDecimal(), rows[house].GetProperty("percent").GetDecimal()));
        Assert.Equal((7_000m, 5_000m), (rows[fuel].GetProperty("amount").GetDecimal(), rows[rig.Allowance].GetProperty("amount").GetDecimal()));
        Assert.Equal((JsonValueKind.Null, true), (rows[shift].GetProperty("amount").ValueKind, rows[shift].GetProperty("variable").GetBoolean()));
        Assert.Equal(5, all.Json.GetProperty("undecided").GetArrayLength());

        // The customer decides on the pay part: the basic salary is none, the others are. A word nobody knows is refused, and what is not sent stays.
        async Task<Identity.Answer> SayAsync(Guid component, string? word) => await _h.PutAsync(rig.Officer, $"/api/hrm/pay-components/{component}",
            new { allowance = word, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.pay_components where id = $1", Ct, component) }, Ct);
        Assert.Contains("errors.hrm.pay.allowance", (await SayAsync(rig.Basic, "perhaps")).Body, StringComparison.Ordinal);
        Assert.Equal("no", (await SayAsync(rig.Basic, "no")).Json.GetProperty("allowance").GetString());
        foreach (var part in new[] { house, fuel, shift })
        {
            Assert.Equal(HttpStatusCode.OK, (await SayAsync(part, "yes")).Status);
        }

        Assert.Equal("no", (await SayAsync(rig.Basic, null)).Json.GetProperty("allowance").GetString());
        var decided = await _h.GetAsync(rig.Officer, url, Ct);
        Assert.DoesNotContain(rig.Basic, decided.Json.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("componentId").GetGuid()));
        Assert.Equal(rig.Allowance, Assert.Single(decided.Json.GetProperty("undecided").EnumerateArray()).GetProperty("componentId").GetGuid());
        Assert.Equal(57_000.45m, decided.Json.GetProperty("totals").EnumerateArray().Sum(t => t.GetProperty("total").GetDecimal()));
        WebAnswers.Same("allowances", decided.Json, "kind", "allowance", "variable");
    }

    [Fact]
    [Trait("Requirement", "FR-HRM-CMP-05")]
    [Trait("Requirement", "GHR-06")]
    public async Task G29_A31_FR_HRM_CMP_05_GHR_06_the_plain_list_of_benefit_claims_gives_a_person_the_own_ones_with_their_amounts_and_no_others()
    {
        var rig = await RigAsync();
        var (me, colleague) = (await _h.UserAsync(Ct, null, "employee"), await _h.UserAsync(Ct, null, "employee"));
        var plan = await PlanAsync(rig);
        foreach (var (user, amount) in new[] { (me, 321m), (colleague, 654m) })
        {
            var enrolment = await EnrolAsync(rig, plan, await HireAsync(rig, user));
            var sent = await _h.PostAsync(user, Claims, new { enrollmentId = enrolment, claimDate = Iso(Today.AddDays(-1)), amountClaimed = amount }, Ct);
            Assert.True(sent.Status == HttpStatusCode.Created, sent.Body);
        }

        var list = await _h.GetAsync(me, "/api/hrm/benefit-claims", Ct);
        Assert.True(list.Status == HttpStatusCode.OK, list.Body);
        Assert.Equal(321m, Assert.Single(list.Json.GetProperty("items").EnumerateArray()).GetProperty("amountClaimed").GetDecimal());
        Assert.Equal(321m, Assert.Single((await _h.GetAsync(me, "/api/hrm/my/benefits", Ct)).Json.GetProperty("claims").EnumerateArray()).GetProperty("amountClaimed").GetDecimal());
    }
}
