using Erp.Hrm.Application.Letters;
using Erp.Hrm.Contracts.Letters;
using Erp.Kernel.Contracts.Metadata;

namespace Erp.Hrm.Infrastructure.Letters;

/// <summary>The letter types by code, switched off ones included: the letter service, whoever decides who sees a letter and the readers of kept letters ask here.</summary>
internal sealed class LetterTypes(IOptionListReader reader, LetterMergeFields merge)
{
    private IReadOnlyDictionary<string, LetterTypeView>? _byCode;

    public async Task<IReadOnlyDictionary<string, LetterTypeView>> ByCodeAsync(CancellationToken cancellationToken) => _byCode ??=
        (await reader.ItemsAsync(LetterEvents.TypeList, false, cancellationToken).ConfigureAwait(false))
            .ToDictionary(i => i.Code, i => LetterRules.TypeOf(i.Code, LetterService.VaultLabel(i.Label), i.Attributes, i.IsActive, Guid.Empty, 0, merge.Fields), StringComparer.Ordinal);

    /// <summary>Whether letters of this type tell of a raise that has not begun (R-3523).</summary>
    public async Task<bool> TellsComingRaiseAsync(string code, CancellationToken cancellationToken) =>
        LetterRules.TellsComingRaise(code, (await ByCodeAsync(cancellationToken).ConfigureAwait(false)).GetValueOrDefault(code)?.EventKinds);
}
