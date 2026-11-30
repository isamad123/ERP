using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Domain.Generated.Cfg;
using Erp.Kernel.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Kernel.Infrastructure.Metadata;

/// <summary>Reads option list items by list code for other modules (contract <see cref="IOptionListReader"/>, CR-122).</summary>
public sealed class OptionListReader(KernelDbContext db) : IOptionListReader
{
    public async Task<IReadOnlyList<OptionItemRecord>> ItemsAsync(string listCode, bool activeOnly, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(listCode);
        var code = listCode.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal);
        var items = await db.Set<OptionListItem>().AsNoTracking()
            .Where(i => db.Set<OptionList>().Any(l => l.Id == i.ListId && EF.Functions.ILike(l.Code, code)) && (!activeOnly || i.IsActive))
            .OrderBy(i => i.Seq).ThenBy(i => i.Code)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. items.Select(i => new OptionItemRecord(i.Code, OptionListAdministration.NamesOf(i.LabelI18n), i.Seq, i.IsActive, i.Attributes.RootElement.Clone()))];
    }
}
