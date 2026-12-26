using System.Text.Json;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Domain.Generated;
using Erp.Kernel.Contracts.Identity;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// Who sees what of a trail, in the product's own words (slice S1.81b, R-1949): the lines of the company's rules as whole sentences in English and Urdu. The published notice keeps them as they
/// were when it was published, so a person's yes is a yes to them; the person's own page, the rules and the approval show the same sentences. A company cannot soften them: they are not part of
/// the text it writes, and an override of the served texts does not reach them.
/// </summary>
internal sealed class TrailWhoSees(IRoleDirectory roles)
{
    private static readonly string[] Languages = ["en", "ur"];

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> Texts = new(() => Languages.ToDictionary(l => l, IReadOnlyDictionary<string, string> (l) =>
    {
        using var stream = typeof(TrailWhoSees).Assembly.GetManifestResourceStream($"Erp.Hrm.Trails.{l}.json") ?? throw new InvalidOperationException($"The trail texts ({l}) are not embedded.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }, StringComparer.Ordinal));

    /// <summary>The lines of a version of the rules. Lines that no longer read show nothing to anybody.</summary>
    public static IReadOnlyList<TrailViewer> Of(TrailPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        try
        {
            return policy.Viewers.Deserialize<List<TrailViewer>>(JsonSerializerOptions.Web) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static JsonDocument Json(IReadOnlyList<TrailViewer> viewers) => JsonSerializer.SerializeToDocument(viewers, JsonSerializerOptions.Web);

    /// <summary>
    /// The refusal of lines that name a role that is not there or one that never sees a trail (CR-199 section 4), by field: <paramref name="written"/> are the role codes in the order the lines
    /// were written, so a message points at its own line.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string[]>> ProblemsAsync(IReadOnlyList<string> written, CancellationToken ct)
    {
        var known = (await roles.FindAsync(written, ct).ConfigureAwait(false)).ToDictionary(r => r.Code, StringComparer.Ordinal);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        for (var i = 0; i < written.Count; i++)
        {
            var role = known.GetValueOrDefault(written[i]);
            if (role is null || TrailViewerRules.IsBarred(role.Code, role.BaselineCode))
            {
                errors[$"viewers[{i}]"] = [role is null ? TrailErrors.ViewerRoleUnknown : TrailErrors.ViewerRoleBarred];
            }
        }

        return errors;
    }

    /// <summary>One sentence per line, in each language; a role that is gone is named by its code.</summary>
    public async Task<IReadOnlyList<(TrailViewer Viewer, IReadOnlyDictionary<string, string> Sentence)>> SentencesAsync(IReadOnlyList<TrailViewer> viewers, CancellationToken ct)
    {
        var names = (await roles.FindAsync([.. viewers.Select(v => v.Role)], ct).ConfigureAwait(false)).ToDictionary(r => r.Code, r => r.Name, StringComparer.Ordinal);
        string Name(string role, string language) => names.GetValueOrDefault(role) is { } n ? n.GetValueOrDefault(language) ?? n.GetValueOrDefault("en") ?? role : role;
        return [.. viewers.Select(v => (v, (IReadOnlyDictionary<string, string>)Languages.ToDictionary(l => l,
            l => Text(l, TrailViewerRules.SentenceKey(v)).Replace("{role}", Name(v.Role, l), StringComparison.Ordinal), StringComparer.Ordinal)))];
    }

    /// <summary>The whole section of a notice in each language: nobody while it runs, each role with what it sees, HR, and that every look is recorded.</summary>
    public async Task<IReadOnlyDictionary<string, string>> SectionAsync(IReadOnlyList<TrailViewer> viewers, CancellationToken ct)
    {
        var sentences = await SentencesAsync(viewers, ct).ConfigureAwait(false);
        return Languages.ToDictionary(l => l, l => string.Join('\n',
        [
            Text(l, "hrm.trail.sees.intro"),
            .. sentences.Count == 0 ? [Text(l, "hrm.trail.sees.nobody")] : sentences.Select(s => s.Sentence[l]),
            Text(l, "hrm.trail.sees.hr"),
            Text(l, "hrm.trail.sees.logged"),
        ]), StringComparer.Ordinal);
    }

    /// <summary>The lines as the API answers them.</summary>
    public async Task<IEnumerable<object>> BodyAsync(IReadOnlyList<TrailViewer> viewers, CancellationToken ct) =>
        (await SentencesAsync(viewers, ct).ConfigureAwait(false)).Select(s => new { role = s.Viewer.Role, reach = s.Viewer.Reach, periods = s.Viewer.Periods, route = s.Viewer.Route, times = s.Viewer.Times, text = s.Sentence });

    private static string Text(string language, string key) => Texts.Value[language][key];
}
