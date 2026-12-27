using Erp.Hrm.Domain.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Relations.Assets;

/// <summary>What the register's page needs beside each asset (slice S1.89 part b, R-2711; FR-HRM-AST-01): who has it now, and which assets wait for somebody. Reads only.</summary>
internal sealed partial class AssetService
{
    /// <summary>Not confirmed by the person who has it, though its type asks for that.</summary>
    public const string WaitingUnconfirmed = "unconfirmed";

    /// <summary>The person who has it asked to give it back.</summary>
    public const string WaitingReturnAsked = "return_asked";

    /// <summary>Still out after the day it was expected back.</summary>
    public const string WaitingOverdue = "overdue";

    /// <summary>The assets that are out and wait for one of the three; another word finds nothing.</summary>
    private IQueryable<Asset> WaitingFor(IQueryable<Asset> assets, string matter, DateOnly today)
    {
        var open = db.Set<AssetIssue>().AsNoTracking().Where(i => i.Status == "issued");
        return matter switch
        {
            WaitingUnconfirmed => assets.Where(a => db.Set<AssetType>().Any(t => t.Id == a.AssetTypeId && t.RequiresAck) && open.Any(i => i.AssetId == a.Id && i.AcknowledgedAt == null)),
            WaitingReturnAsked => assets.Where(a => open.Any(i => i.AssetId == a.Id && i.ReturnRequestedAt != null)),
            WaitingOverdue => assets.Where(a => open.Any(i => i.AssetId == a.Id && i.ExpectedReturnOn != null && i.ExpectedReturnOn < today)),
            _ => assets.Where(a => false),
        };
    }

    /// <summary>The open issue of each asset shown: the employment by its number, never a name (the page asks the employee list for names, which follows the reader's own field rules).</summary>
    private async Task<IEnumerable<object>> HoldersAsync(IReadOnlyCollection<Asset> shown, CancellationToken ct)
    {
        var ids = shown.Select(a => a.Id).ToList();
        var open = await db.Set<AssetIssue>().AsNoTracking().Where(i => ids.Contains(i.AssetId) && i.Status == "issued").ToListAsync(ct).ConfigureAwait(false);
        var people = open.Select(i => i.EmploymentId).Distinct().ToList();
        var numbers = await db.Set<Employment>().AsNoTracking().Where(e => people.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.EmployeeNo, ct).ConfigureAwait(false);
        return open.Select(i => new { i.AssetId, i.EmploymentId, employeeNo = numbers.GetValueOrDefault(i.EmploymentId), i.IssuedOn, i.ExpectedReturnOn, i.AcknowledgedAt, i.ReturnRequestedAt });
    }
}
