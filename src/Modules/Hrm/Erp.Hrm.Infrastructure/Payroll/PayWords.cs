using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// The words the rules of a company look for on a pay part (slice G6, R-3282; FR-HRM-PAY-02): whether a part counts for tax or a contribution is a word somebody writes on it, and a misspelt one is not found and says
/// nothing. The page of a pay part offers these instead of a free text. They come from the company's own policies, in force on the day or later; no word is in the product.
/// </summary>
/// <param name="Tax">The words of the tax rules' base with what each does: added to the taxable income, taken off, or left out.</param>
/// <param name="Other">The words of the contribution schemes' bases and of the partly exempt amounts, that are not among the first.</param>
/// <param name="Kinds">The kinds of irregular payment the tax rules name.</param>
internal sealed record PayWords(IReadOnlyList<PayWord> Tax, IReadOnlyList<string> Other, IReadOnlyList<string> Kinds)
{
    public static async Task<PayWords> OfAsync(HrmDbContext db, Guid companyId, DateOnly day, CancellationToken ct)
    {
        string[] types = [TaxRulePolicy.PolicyType, ContributionSchemePolicy.PolicyType];
        var policies = await (from p in db.Set<Policy>().AsNoTracking()
                              join v in db.Set<PolicyVersion>().AsNoTracking() on p.Id equals v.PolicyId
                              where p.CompanyId == companyId && types.Contains(p.PolicyType) && v.Status != "draft" && (v.ValidTo == null || v.ValidTo > day)
                              select new { p.PolicyType, v.Parameters }).ToListAsync(ct).ConfigureAwait(false);
        var tax = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var other = new SortedSet<string>(StringComparer.Ordinal);
        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var policy in policies)
        {
            try
            {
                if (policy.PolicyType == ContributionSchemePolicy.PolicyType)
                {
                    var scheme = ContributionSchemePolicy.Read(policy.Parameters.RootElement);
                    other.UnionWith(scheme.Base.Include.Concat(scheme.Base.Exclude));
                    continue;
                }

                var rule = TaxRulePolicy.Read(policy.Parameters.RootElement);
                foreach (var (words, effect) in new[] { (rule.Include, "added"), (rule.Subtract, "taken_off"), (rule.Exclude, "left_out") })
                {
                    foreach (var word in words)
                    {
                        tax.TryAdd(word, effect);
                    }
                }

                other.UnionWith((rule.Exemptions ?? []).SelectMany(e => e.ExemptUpTo.SelectMany(l => l.Base ?? []).Append(e.Flag ?? string.Empty)).Where(w => w.Length > 0));
                kinds.UnionWith((rule.Irregular?.Kinds ?? []).Select(k => k.Kind));
            }
            catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // An unreadable policy offers no words; the calculation already stops the people it applies to.
            }
        }

        return new PayWords([.. tax.Select(t => new PayWord(t.Key, t.Value))], [.. other.Where(w => !tax.ContainsKey(w))], [.. kinds]);
    }
}

/// <summary>One word of a tax rule and its effect: <c>added</c>, <c>taken_off</c> or <c>left_out</c>.</summary>
internal sealed record PayWord(string Word, string Effect);
