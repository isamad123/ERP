using System.Net;
using Erp.IntegrationTests.PayRuns;

namespace Erp.IntegrationTests.YearCycle;

/// <summary>What the second part needs in a company (slice S1.83c): the group's one currency, a pay structure in another one, and the person who comes from the first company.</summary>
internal sealed partial class YearCompany
{
    /// <summary>The TEST second currency: any other of the reference list.</summary>
    public string Foreign { get; private set; } = string.Empty;

    /// <summary>The structure of pay agreed in the second currency: one component that counts for no tax and no contribution (R-2066).</summary>
    public Guid AbroadStructure { get; private set; }

    public Guid LineManager => _managerUser;

    /// <summary>The second company of a group pays in the first one's currency (a loan moves only then, R-2067); the harness gives each company an odd one of its own.</summary>
    private async Task InCurrencyOfAsync(YearCompany first)
    {
        await _h.ExecAsync("update org.companies set base_currency_code = $1 where id = $2", Ct, first.Currency, Company);
        await _h.ExecAsync("update hrm.pay_groups set currency_code = $1 where id = $2", Ct, first.Currency, Pay.Group);
    }

    private async Task PartTwoPayAsync()
    {
        if (Script.People.Any(p => p.Early.Count > 0))
        {
            object plain = new { validFrom = Iso(RulesFrom), method = "manual", proRataRule = "none", statutoryFlags = new { } };
            Components[Parts.EarlyPaid] = await Pay.ComponentAsync("reimbursement", 51, plain, oneTime: true);
            Components[Parts.EarlyTaken] = await Pay.ComponentAsync("deduction", 52, plain, oneTime: true);
        }

        if (!Script.People.Any(p => p.Abroad))
        {
            return;
        }

        Foreign = (await _h.ScalarAsync<string>("select code::text from ref.currencies where code <> $1 order by code limit 1", Ct, Currency)).Trim();
        var component = await Pay.ComponentAsync("earning", 50, new { validFrom = Iso(RulesFrom), method = "fixed", proRataRule = "calendar_days", statutoryFlags = new { taxable = false } });
        Components[Parts.Abroad] = component;
        var created = await PostAsync(Pay.Manager, "/api/hrm/salary-structures", new { companyId = Company, code = PayRunRig.Code("S"), nameI18n = new { en = "TEST pay abroad", ur = "ٹیسٹ بیرونی تنخواہ" } }, Ct);
        Assert.True(created.Status == HttpStatusCode.Created, created.Body);
        AbroadStructure = created.Json.GetProperty("id").GetGuid();
        var set = await _h.PutAsync(Pay.Manager, $"/api/hrm/salary-structures/{AbroadStructure}", new
        {
            rowVersion = created.Json.GetProperty("rowVersion").GetInt64(),
            components = new { validFrom = Iso(RulesFrom), items = new[] { new { componentId = component.Id, evaluationOrder = 1, isMandatory = false, currencyCode = Foreign } } },
        }, Ct);
        Assert.True(set.Status == HttpStatusCode.OK, set.Body);
    }

    /// <summary>A salary from a date, in the structure the person is paid by.</summary>
    public Task SalaryAsync(Story s, PayFrom pay) => s.Abroad
        ? Pay.PayAsync(People[s.Key].Employment, AbroadStructure, pay.From, (Components[Parts.Abroad].Id, pay.Basic))
        : pay.Corrects ? CorrectSalaryAsync(s, pay) : Pay.PayAsync(People[s.Key].Employment, Structure, pay.From, (Components[Parts.Basic].Id, pay.Basic));

    /// <summary>The salary in force was typed wrong: corrected from its first day, by two people (G7, R-3768).</summary>
    private async Task CorrectSalaryAsync(Story s, PayFrom pay)
    {
        Tick();
        var asked = await PostAsync(Pay.Manager, $"/api/hrm/employments/{People[s.Key].Employment}/compensation", new
        {
            structureId = Structure, validFrom = Iso(pay.From), reasonCode = "correction", correction = true, reason = "TEST typed wrong", lines = new[] { new { componentId = Components[Parts.Basic].Id, amount = pay.Basic } },
        }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        var agreed = await PostAsync(Checker, $"/api/iam/maker-checker-requests/{asked.Json.GetProperty("requestId").GetGuid()}/approve", new { reason = "agreed" }, Ct);
        Assert.True(agreed.Status == HttpStatusCode.OK, agreed.Body);
    }

    /// <summary>HR of the first company records the move for a coming date: service, leave and loan go along (FR-XM-30).</summary>
    public async Task SendAsync(Story s, DateOnly on, YearCompany to)
    {
        var moved = await PostAsync(Hr, $"/api/hrm/employments/{People[s.Key].Employment}/transfer", new
        {
            toCompanyId = to.Company, effectiveDate = Iso(on),
            assignment = new { orgUnitId = to._place.OrgUnit, branchId = to._place.Branch, title = "Officer", payGroupId = to.Pay.Group, managerEmploymentId = to._manager },
            carryOver = new { service = "keep", leave = "carry", loans = "carry" }, rowVersion = await _h.ScalarAsync<long>("select row_version from hrm.employments where id = $1", Ct, People[s.Key].Employment),
        }, Ct);
        Assert.True(moved.Status == HttpStatusCode.Created, moved.Body);
    }

    /// <summary>The first day in the second company: the linked employment is there; HR enters the new salary and the accounts.</summary>
    public async Task ReceiveAsync(Story s, YearCompany from)
    {
        var id = await _h.ScalarAsync<Guid>("select id from hrm.employments where previous_employment_id = $1 and company_id = $2 and status = 'active'", Ct, from.People[s.Key].Employment, Company);
        await StartAsync(s, id, from.People[s.Key].User);
    }

    /// <summary>The rate of a month's payroll: asked for by one person, agreed by another.</summary>
    public async Task RateAsync(DateOnly month, decimal rate, string why)
    {
        var asked = await PostAsync(Asker, $"/api/hrm/pay-periods/{await PeriodAsync(month)}/rates", new { fromCurrency = Foreign, rate, rateDate = Iso(YearScript.MonthEnd(month)), source = "TEST rate sheet", reason = why }, Ct);
        Assert.True(asked.Status == HttpStatusCode.Accepted, asked.Body);
        await ApproveHeldAsync(asked, Checker);
    }
}
