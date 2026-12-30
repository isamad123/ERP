#pragma warning disable CA1861 // literal test data arrays, each used once
using System.Net;
using Erp.IntegrationTests.Identity;
using Erp.IntegrationTests.Tenancy;

namespace Erp.IntegrationTests.Access;

/// <summary>What a person is not shown stays as it is stored when they save (FR-ADM-SEC-05; R-3486, R-3487): the draft of an expense claim and a new version of a shift.</summary>
[Collection(TenancyGroup.Name)]
public sealed class ClosedDraftTests(TenancyFixture fx) : ClosedPagesRig(fx, "cpd")
{
    private static void Saved(Answer answer) => Assert.True(answer.Status is HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted, answer.Body);

    /// <summary>X2 (R-3486): whoever prepares somebody's claim and is not shown the quantity and the rate saves the draft without them: both stay as they are stored, and neither is changed.</summary>
    [Fact]
    public async Task X2_R3486_FR_ADM_SEC_05_FR_HRM_EXP_02_the_draft_of_a_claim_keeps_the_quantity_and_the_rate_the_person_is_not_shown()
    {
        var company = await _h.CompanyAsync(Ct);
        var user = await _h.UserAsync(Ct, null, "employee");
        var claim = await _h.RowAsync("hrm.expense_claims", company, new Dictionary<string, object?> { ["status"] = "draft", ["reimburse_via"] = "payment_batch", ["currency_code"] = "PKR" }, Ct);
        await _h.ExecAsync("update hrm.employments set user_ref = $2, status = 'active' where id = $1", Ct, claim["employment_id"], user);
        var line = await RowAsync("hrm.expense_claim_lines", company, ("claim_id", claim["id"]), ("quantity", 12m), ("exchange_rate", 281.5m), ("original_currency_code", "USD"), ("original_amount", 10m), ("amount", 2815m));
        await _h.ExecAsync("update hrm.expense_categories set kind = 'mileage', is_active = true where id = (select category_id from hrm.expense_claim_lines where id = $1)", Ct, line);
        await ClassAsync("hrm.expense_claim_lines", "quantity", "exchange_rate");

        var path = $"/api/hrm/expense-claims/{claim["id"]}";
        async Task<Answer> SaveAsync(Guid who, decimal? quantity)
        {
            var shown = (await OkAsync(_reader, path + "/detail")).Json;
            var stored = shown.GetProperty("lines")[0];
            return await _h.PutAsync(who, path, new
            {
                reimburseVia = "payment_batch", title = "Kept", rowVersion = shown.GetProperty("rowVersion").GetInt64(),
                lines = new[] { new { id = line, categoryId = stored.GetProperty("categoryId").GetGuid(), expenseDate = stored.GetProperty("expenseDate").GetString(), amount = 20m, currencyCode = "USD", quantity } },
            }, Ct);
        }

        Task<string> StoredAsync() => _h.ScalarAsync<string>("select trim_scale(quantity) || ' ' || trim_scale(exchange_rate) || ' ' || trim_scale(original_amount) from hrm.expense_claim_lines where id = $1", Ct, line);
        var saved = await SaveAsync(_plain, null);
        Assert.True(saved.Status == HttpStatusCode.OK, saved.Body);
        Assert.True(saved.Json.GetProperty("lines")[0].GetProperty("quantityHidden").GetBoolean());
        Assert.Equal("12 281.5 20", await StoredAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await SaveAsync(_plain, 13m)).Status);
        Assert.Equal("12 281.5 20", await StoredAsync());

        // Whoever sees the figure must give it, as before, and may change it.
        Assert.Equal(HttpStatusCode.BadRequest, (await SaveAsync(user, null)).Status);
    }

    /// <summary>X2 (R-3487): the answers about a shift leave out what the customer classed, and a new version keeps it.</summary>
    [Fact]
    public async Task X2_R3487_FR_ADM_SEC_05_FR_HRM_ATT_06_a_new_version_of_a_shift_keeps_the_minutes_the_person_is_not_shown()
    {
        var company = await _h.CompanyAsync(Ct);
        var made = await _h.PostAsync(_writer, "/api/hrm/shifts", new
        {
            companyId = company, code = "S" + Guid.NewGuid().ToString("N")[..6], nameI18n = new { en = "Day", ur = "دن" }, shiftType = "fixed", startTime = "09:00:00", endTime = "17:00:00", crossesMidnight = false, minFullDayMinutes = 420,
        }, Ct);
        Saved(made);
        var shift = made.Json.GetProperty("id").GetGuid();
        await ClassAsync("hrm.shifts", "min_full_day_minutes");
        Task<Answer> ChangeAsync(Guid who, int? minutes) => _h.PutAsync(who, $"/api/hrm/shifts/{shift}",
            new { startTime = "08:30:00", endTime = "17:00:00", minFullDayMinutes = minutes, effectiveFrom = Iso(_h.Today.AddDays(30)), rowVersion = made.Json.GetProperty("rowVersion").GetInt64() }, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeAsync(_plain, 300)).Status);
        var changed = await ChangeAsync(_plain, null);
        Assert.True(changed.Status == HttpStatusCode.OK, changed.Body);
        Assert.DoesNotContain("minFullDayMinutes", Shown(changed.Json));
        Assert.Equal(420, await _h.ScalarAsync<int>("select min_full_day_minutes from hrm.shifts where id = $1", Ct, changed.Json.GetProperty("id").GetGuid()));
    }
}
