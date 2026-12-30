using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Kernel.Contracts.Metadata;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The templates of job adverts and offers (G15, R-3533; FR-HRM-REC-02, -10), kept as items of the two option lists through the kernel's option list service, so the change log and the checks of codes and
/// names are the same. An advert text passes the sanitiser when it is saved (and again when an advert is made from it and when it is shown, R-695); an offer text is plain text and is shown as text only.
/// </summary>
internal sealed class RecruitmentTemplates(IPermissionChecker permissions, IOptionListAdministration lists, IOptionListReader reader) : IRecruitmentTemplates
{
    private static readonly (string Kind, string List, string En, string Ur)[] Kinds =
    [
        (TemplateRules.Posting, PostingService.TemplateList, "descriptionEn", "descriptionUr"),
        (TemplateRules.Offer, RecruitmentNames.OfferTemplateList, "termsEn", "termsUr"),
    ];

    public async Task<PeopleResult> ChoicesAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.RequisitionsRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var templates = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (kind, list, en, ur) in Kinds)
        {
            var items = await reader.ItemsAsync(list, activeOnly: true, cancellationToken).ConfigureAwait(false);
            templates[kind] = items.Select(i => new { code = i.Code, name = Name(i.Label), languages = new[] { (Code: "en", Key: en), (Code: "ur", Key: ur) }.Where(l => Text(i.Attributes, l.Key).Length > 0).Select(l => l.Code) });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { employmentTypes = (await EmploymentKinds.TypesAsync(reader, false, cancellationToken).ConfigureAwait(false)).Select(t => new { code = t.Code, name = t.Name }), templates });
    }

    public async Task<PeopleResult> ListAsync(CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PipelinesManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var rows = new List<object>();
        foreach (var kind in Kinds)
        {
            rows.AddRange((await DetailAsync(kind.List, cancellationToken).ConfigureAwait(false))?.Items.Select(i => View(kind, i)) ?? []);
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { items = rows, offerWords = TemplateRules.OfferWords });
    }

    public Task<PeopleResult> CreateAsync(RecruitmentTemplateWrite write, CancellationToken cancellationToken) => SaveAsync(null, write, cancellationToken);

    public Task<PeopleResult> UpdateAsync(Guid id, RecruitmentTemplateWrite write, CancellationToken cancellationToken) => SaveAsync(id, write, cancellationToken);

    private async Task<PeopleResult> SaveAsync(Guid? id, RecruitmentTemplateWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.PipelinesManage, ct).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var kind = Kinds.FirstOrDefault(k => k.Kind == write.Kind);
        if (kind.List is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["kind"] = [RecruitmentErrors.Invalid] });
        }

        var offer = kind.Kind == TemplateRules.Offer;
        var (en, ur) = (Clean(write.TextEn, offer), Clean(write.TextUr, offer));
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (field, text) in new[] { ("textEn", en), ("textUr", ur) })
        {
            if (text.Length > (offer ? TemplateRules.OfferLength : RichText.MaxLength))
            {
                errors[field] = [RecruitmentErrors.TooLong];
            }
            else if (offer && TemplateRules.UnknownWords(text).Count > 0)
            {
                errors[field] = [TemplateRules.UnknownWord];
            }
        }

        if (Empty(en, offer) && Empty(ur, offer))
        {
            errors["textEn"] = [TemplateRules.TextRequired];
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        if (await DetailAsync(kind.List, ct).ConfigureAwait(false) is not { } detail)
        {
            return PeopleResult.NotFound;
        }

        var name = new Names(write.Name?.GetValueOrDefault("en"), write.Name?.GetValueOrDefault("ur"));
        try
        {
            OptionListDetail saved;
            if (id is { } itemId)
            {
                if (detail.Items.FirstOrDefault(i => i.Id == itemId) is not { } item)
                {
                    return PeopleResult.NotFound;
                }

                if (write.RowVersion is not { } expected)
                {
                    return PeopleResult.Invalid(PersonServiceKeys.RowVersionRequired);
                }

                // Whatever else the item carries stays as it is.
                var attributes = item.Attributes is { ValueKind: JsonValueKind.Object } kept ? JsonObject.Create(kept)! : [];
                (attributes[kind.En], attributes[kind.Ur]) = (en, ur);
                saved = await lists.EditItemAsync(detail.Id, itemId, new OptionItemEdit(name, write.IsActive ?? item.IsActive, expected, JsonSerializer.SerializeToElement(attributes)), ct).ConfigureAwait(false);
                return new PeopleResult(PeopleOutcome.Done, Body: View(kind, saved.Items.First(i => i.Id == itemId)));
            }

            saved = await lists.AddItemAsync(detail.Id, new OptionItemCreate(write.Code, name, write.IsActive ?? true, JsonSerializer.SerializeToElement(new JsonObject { [kind.En] = en, [kind.Ur] = ur })), ct).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: View(kind, saved.Items.First(i => string.Equals(i.Code, write.Code?.Trim(), StringComparison.OrdinalIgnoreCase))));
        }
        catch (MetadataRefusedException ex)
        {
            // The kernel calls the name of an item its label.
            var field = ex.Field is null ? null : ex.Field.Replace("label", "name", StringComparison.Ordinal);
            return ex.Status == 409 && field is null ? PeopleResult.Conflict(ex.ErrorKey) : field is not null ? PeopleResult.Fields(new Dictionary<string, string[]> { [field] = [ex.ErrorKey] }) : PeopleResult.Invalid(ex.ErrorKey);
        }
    }

    private async Task<OptionListDetail?> DetailAsync(string code, CancellationToken ct)
    {
        var list = (await lists.ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase));
        return list is null ? null : await lists.GetAsync(list.Id, ct).ConfigureAwait(false);
    }

    private static string Clean(string? text, bool offer) =>
        offer ? new string([.. (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Where(c => c == '\n' || !char.IsControl(c))]).Trim() : RichText.Sanitize(text);

    private static bool Empty(string text, bool offer) => string.IsNullOrWhiteSpace(offer ? text : RichText.PlainText(text));

    private static string Text(JsonElement? attributes, string key) =>
        attributes is { ValueKind: JsonValueKind.Object } a && a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;

    private static object Name(Names label) => new { en = label.En, ur = label.Ur };

    private static object View((string Kind, string List, string En, string Ur) kind, OptionItemView i) => new
    {
        id = i.Id, kind = kind.Kind, code = i.Code, name = Name(i.Label), isActive = i.IsActive, rowVersion = i.RowVersion,
        // A text saved by an earlier release or a pack is sanitised on its way out too.
        textEn = kind.Kind == TemplateRules.Posting ? RichText.Sanitize(Text(i.Attributes, kind.En)) : Text(i.Attributes, kind.En),
        textUr = kind.Kind == TemplateRules.Posting ? RichText.Sanitize(Text(i.Attributes, kind.Ur)) : Text(i.Attributes, kind.Ur),
    };
}
