using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Domain.Generated.Cfg;
using Erp.Kernel.Infrastructure.Generated;
using Microsoft.EntityFrameworkCore;

namespace Erp.Kernel.Infrastructure.Metadata;

/// <summary>Reads option list items by list code for other modules (contract <see cref="IOptionListReader"/>, CR-122). List codes are lower case (the code check and the set-up keep them so).</summary>
public sealed class OptionListReader(KernelDbContext db) : IOptionListReader
{
    public async Task<IReadOnlyList<OptionItemRecord>> ItemsAsync(string listCode, bool activeOnly, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(listCode);
        var code = listCode.ToLowerInvariant();
        var listId = await db.Set<OptionList>().AsNoTracking().Where(l => l.Code == code).Select(l => (Guid?)l.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (listId is not { } id)
        {
            return [];
        }

        var items = await db.Set<OptionListItem>().AsNoTracking().Where(i => i.ListId == id && (!activeOnly || i.IsActive)).OrderBy(i => i.Seq).ThenBy(i => i.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. items.Select(i => new OptionItemRecord(i.Code, OptionListAdministration.NamesOf(i.LabelI18n), i.Seq, i.IsActive, i.Attributes.RootElement.Clone()))];
    }
}
