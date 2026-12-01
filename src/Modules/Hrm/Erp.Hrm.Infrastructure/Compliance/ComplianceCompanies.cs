using Erp.Hrm.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Compliance;

/// <summary>The company a compliance record is made for must be one of this customer's (a company id of another customer is refused as a field error, never reaches the database; slice S1.46a).</summary>
internal static class ComplianceCompanies
{
    public static async Task<bool> ExistsAsync(HrmDbContext db, Guid companyId, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<Guid>($"select id as \"Value\" from org.companies where id = {companyId} and not is_deleted").ToListAsync(cancellationToken).ConfigureAwait(false)).Count > 0;
}
