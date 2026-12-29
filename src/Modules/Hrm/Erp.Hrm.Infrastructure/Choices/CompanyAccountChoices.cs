using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Choices;

/// <summary>One company bank account as a form offers it: the bank, the account title and the currency, never a number (R-3271).</summary>
internal sealed record CompanyAccountChoice(Guid Id, string? BankNameI18n, string BankCode, string AccountTitle, string CurrencyCode);

internal static class CompanyAccountChoices
{
    public static async Task<List<object>> ReadAsync(HrmDbContext db, Guid companyId, CancellationToken ct) =>
        (await db.Database.SqlQuery<CompanyAccountChoice>($"""
            select a.id as "Id", b.name_i18n::text as "BankNameI18n", a.bank_code::text as "BankCode", a.account_title as "AccountTitle", a.currency_code::text as "CurrencyCode"
            from org.company_bank_accounts a left join ref.banks b on b.code = a.bank_code
            where a.company_id = {companyId} and not a.is_deleted
            order by a.bank_code, a.account_title, a.id
            """).ToListAsync(ct).ConfigureAwait(false))
        .Select(a => (object)new
        {
            id = a.Id, bankCode = a.BankCode, bankName = a.BankNameI18n is null ? (System.Text.Json.JsonElement?)null : System.Text.Json.JsonDocument.Parse(a.BankNameI18n).RootElement.Clone(),
            accountTitle = a.AccountTitle, currencyCode = a.CurrencyCode,
        }).ToList();
}
