using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.Kernel.Application.Notifications;
using Erp.Kernel.Domain.Notifications;
using Erp.Kernel.Domain.Workflow;

namespace Erp.Kernel.Infrastructure.Notifications;

/// <summary>
/// The title and body of a product text in one language. The e-mail of the event uses <see cref="EmailSubject"/> and
/// <see cref="EmailBody"/> when the catalogue gives them, else the title and body (slice S1.11b2, plan point P5).
/// </summary>
public sealed record NotificationTextSpec(string Title, string Body, string? EmailSubject = null, string? EmailBody = null)
{
    public string MailSubject => EmailSubject ?? Title;

    public string MailBody => EmailBody ?? Body;
}

/// <summary>
/// Who an event names by itself: users held in payload properties, fixed role codes and role codes held in a payload property. <see cref="Except"/> (R-1752; additive) names payload properties
/// holding people who are never told this event, whether the entry, a role or a customer's rule names them: somebody the event is about who may not know of it yet.
/// </summary>
public sealed record NotificationAudienceSpec(IReadOnlyList<string> UserProperties, IReadOnlyList<string> Roles, string? RoleProperty, IReadOnlyList<string>? Except = null);

/// <summary>
/// One notifiable event of a module's catalogue (slice S1.11 Build item 8, HRM-NTF-02). <see cref="Code"/> is the code
/// customers see in templates, rules and items; <see cref="Source"/> is the outbox event type it comes from, and
/// <see cref="When"/> narrows a source event to one payload value (for example an alert of kind <c>job_failed</c>).
/// <see cref="Private"/> (R-3867; additive): only the item in the own list of the people the event names. No e-mail, no push and no rule of the customer, so neither the log of
/// sent messages nor another reader can tell who was told.
/// </summary>
public sealed record NotificationEventSpec(
    string Code,
    string Module,
    string Source,
    IReadOnlyDictionary<string, string> When,
    string Group,
    bool Mandatory,
    IReadOnlyDictionary<string, IReadOnlyList<string>> MandatoryWhen,
    bool Audited,
    string? LinkProperty,
    string? LinkTemplate,
    string? CompanyProperty,
    string? FieldsFrom,
    IReadOnlyList<NotificationField> Fields,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Choices,
    NotificationAudienceSpec Audience,
    IReadOnlyDictionary<string, NotificationTextSpec> Texts,
    bool Direct = false,
    bool Push = false,
    bool Webhook = false,
    bool Confidential = false,
    bool Private = false,
    string? PushTitle = null,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, NotificationGroupName>>? Labels = null,
    bool Leavers = false)
{
    /// <summary>
    /// A direct entry (the identity e-mails of slice S1.11b2) comes from no outbox event: the identity services queue its
    /// e-mail themselves, because it carries a link or code that must never be written to an event. E-mail only.
    /// </summary>
    public bool EmailOnly => Direct;

    /// <summary>The fields as the workflow condition format sees them (rules of ruling Q14).</summary>
    public IReadOnlyDictionary<string, RouteField> RouteFields =>
        Fields.ToDictionary(f => f.Name, f => new RouteField(f.Name, f.Type, Choices.TryGetValue(f.Name, out var c) ? c : []), StringComparer.Ordinal);

    public IReadOnlyDictionary<string, NotificationField> FieldMap => Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
}

/// <summary>A module's catalogue file as text (<c>Access/notification-events.json</c>), registered by each module in both hosts.</summary>
public sealed record NotificationManifestSource(string Json);

/// <summary>
/// The catalogue of notifiable events of the installed modules (the kernel's is embedded). A host fails to start when a
/// manifest is wrong, like the job catalogue. Preference groups follow ruling Q11 (approvals, my requests, documents and
/// system), and since part G12 (R-3641) pay, time and attendance, work tasks, learning and performance, and news, which were
/// all "system" before: a choice a person made for "system" holds for them until the person chooses for them.
/// </summary>
public sealed partial class NotificationCatalog
{
    /// <summary>The payload property that names the people an event is about who may not know of it yet (R-1752).</summary>
    public const string WithheldFrom = "withheld_from";

    public const string FileName = "notification-events.json";

    public static string KernelJson { get; } = LoadKernel();

    public static IReadOnlyList<string> Groups { get; } = ["approvals", "my_requests", "documents", "pay", "time", "work", "talent", "news", SystemGroup];

    public const string SystemGroup = "system";

    /// <summary>The general titles a pushed event may carry instead of its own (R-3642): each is a text <c>notifications.push.&lt;title&gt;</c> of the phone app.</summary>
    public static IReadOnlyList<string> PushTitles { get; } = ["approval", "request", "task", "attendance", "pay"];

    /// <summary>The group whose stored choice holds for <paramref name="group"/> while the person has made none of its own (R-3641); null for the groups of release 1.0.</summary>
    public static string? FallbackGroup(string group) => group is "pay" or "time" or "work" or "talent" or "news" ? SystemGroup : null;

    /// <summary>The names of the groups in English and Urdu, for screens and the phone (the kernel catalogue's <c>groups</c>).</summary>
    public static IReadOnlyDictionary<string, NotificationGroupName> GroupNames { get; } = ReadGroupNames(KernelJson);

    private static Dictionary<string, NotificationGroupName> ReadGroupNames(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("groups").EnumerateArray().ToDictionary(
            g => g.GetProperty("code").GetString()!, g => new NotificationGroupName(g.GetProperty("en").GetString()!, g.GetProperty("ur").GetString()!), StringComparer.Ordinal);
    }

    private readonly Dictionary<string, NotificationEventSpec> _byCode;

    public NotificationCatalog(IEnumerable<NotificationManifestSource> sources)
        : this(Parse(KernelJson).Concat((sources ?? throw new ArgumentNullException(nameof(sources))).SelectMany(s => Parse(s.Json))))
    {
    }

    public NotificationCatalog(IEnumerable<NotificationEventSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        var list = specs.ToList();
        var problems = list.SelectMany(s => Check(s).Select(p => $"{s.Code}: {p}")).ToList();
        problems.AddRange(list.GroupBy(s => s.Code, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => $"{g.Key}: declared twice"));
        if (problems.Count > 0)
        {
            throw new InvalidDataException("Notification catalogue problems: " + string.Join("; ", problems));
        }

        _byCode = list.ToDictionary(s => s.Code, StringComparer.Ordinal);
    }

    public IReadOnlyCollection<NotificationEventSpec> All => _byCode.Values;

    public NotificationEventSpec? Find(string code) => _byCode.GetValueOrDefault(code);

    /// <summary>The events one outbox event type can give (a payload decides among the ones with <see cref="NotificationEventSpec.When"/>).</summary>
    public IEnumerable<NotificationEventSpec> ForSource(string eventType) => _byCode.Values.Where(s => s.Source == eventType);

    public bool Accepts(string eventType) => _byCode.Values.Any(s => s.Source == eventType);


    private static string LoadKernel()
    {
        using var stream = typeof(NotificationCatalog).Assembly.GetManifestResourceStream("Erp.Kernel.Infrastructure.Access.notification-events.json")
            ?? throw new InvalidOperationException("notification-events.json is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Catalogue files of the module folders (<c>Access</c> folders), when they have one.</summary>
    public static IReadOnlyList<NotificationEventSpec> FromFolders(IEnumerable<string> folders)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var specs = new List<NotificationEventSpec>();
        foreach (var folder in folders)
        {
            var path = Path.Combine(folder, FileName);
            if (File.Exists(path))
            {
                specs.AddRange(Parse(File.ReadAllText(path)));
            }
        }

        return specs;
    }

    public static IReadOnlyList<NotificationEventSpec> Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var doc = JsonDocument.Parse(json);
        var module = doc.RootElement.GetProperty("module").GetString()!;
        var specs = new List<NotificationEventSpec>();
        foreach (var e in doc.RootElement.GetProperty("events").EnumerateArray())
        {
            var fields = new List<NotificationField>();
            var choices = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var labels = new Dictionary<string, IReadOnlyDictionary<string, NotificationGroupName>>(StringComparer.Ordinal);
            foreach (var f in e.GetProperty("fields").EnumerateArray())
            {
                var name = f.GetProperty("name").GetString()!;
                fields.Add(new NotificationField(name, f.GetProperty("type").GetString()!, f.GetProperty("class").GetString()!));
                if (f.TryGetProperty("choices", out var c))
                {
                    choices[name] = [.. c.EnumerateArray().Select(x => x.GetString()!)];
                }

                // Part G12 (B62): what a text shows instead of an internal word, in both languages.
                if (f.TryGetProperty("labels", out var shown))
                {
                    labels[name] = shown.EnumerateObject().ToDictionary(x => x.Name, x => new NotificationGroupName(x.Value.GetProperty("en").GetString()!, x.Value.GetProperty("ur").GetString()!), StringComparer.Ordinal);
                }
            }

            var audience = e.GetProperty("audience");
            var texts = new Dictionary<string, NotificationTextSpec>(StringComparer.Ordinal);
            foreach (var language in e.GetProperty("texts").EnumerateObject())
            {
                var email = language.Value.TryGetProperty("email", out var mail) ? mail : (JsonElement?)null;
                texts[language.Name] = new NotificationTextSpec(language.Value.GetProperty("title").GetString()!, language.Value.GetProperty("body").GetString()!,
                    email?.GetProperty("subject").GetString(), email?.GetProperty("body").GetString());
            }

            specs.Add(new NotificationEventSpec(
                e.GetProperty("code").GetString()!,
                module,
                e.TryGetProperty("source", out var source) ? source.GetString()! : string.Empty,
                e.TryGetProperty("when", out var when) ? when.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal) : [],
                e.GetProperty("group").GetString()!,
                e.TryGetProperty("mandatory", out var m) && m.GetBoolean(),
                e.TryGetProperty("mandatory_when", out var mw)
                    ? mw.EnumerateObject().ToDictionary(p => p.Name, p => (IReadOnlyList<string>)[.. p.Value.EnumerateArray().Select(x => x.GetString()!)], StringComparer.Ordinal)
                    : new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal),
                e.TryGetProperty("audited", out var a) && a.GetBoolean(),
                e.TryGetProperty("link", out var link) ? link.GetString() : null,
                e.TryGetProperty("link_template", out var lt) ? lt.GetString() : null,
                e.TryGetProperty("company", out var company) ? company.GetString() : null,
                e.TryGetProperty("fields_from", out var from) ? from.GetString() : null,
                fields,
                choices,
                new NotificationAudienceSpec(
                    audience.TryGetProperty("users", out var users) ? [.. users.EnumerateArray().Select(x => x.GetString()!)] : [],
                    audience.TryGetProperty("roles", out var roles) ? [.. roles.EnumerateArray().Select(x => x.GetString()!)] : [],
                    audience.TryGetProperty("role_property", out var rp) ? rp.GetString() : null,
                    audience.TryGetProperty("except", out var except) ? [.. except.EnumerateArray().Select(x => x.GetString()!)] : []),
                texts,
                e.TryGetProperty("direct", out var direct) && direct.GetBoolean(),
                e.TryGetProperty("push", out var push) && push.GetBoolean(), // S1.61b: the people the event names are also told by push
                e.TryGetProperty("webhook", out var webhook) && webhook.GetBoolean(), // S1.74b: customers may subscribe a webhook endpoint to it
                e.TryGetProperty("confidential", out var confidential) && confidential.GetBoolean(), // X2: the message log answers no recipient, text or link
                e.TryGetProperty("private", out var secret) && secret.GetBoolean(), // G34: nobody but the person can tell that they were told
                e.TryGetProperty("push_title", out var pushTitle) ? pushTitle.GetString() : null, // part G12 (R-3642): a general phone title
                labels,
                e.TryGetProperty("leavers", out var leavers) && leavers.GetBoolean())); // G24 (R-3861): also sent to a person who left and has the limited sign-in
        }

        return specs;
    }

    /// <summary>The problems of one catalogue entry: code and group, texts in English and Urdu, and the template check on every text.</summary>
    public static IReadOnlyList<string> Check(NotificationEventSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var problems = new List<string>();
        if (!CodePattern().IsMatch(spec.Code) || spec.Code.Length > 40)
        {
            problems.Add("code must be lower case words with dots or underscores, at most 40 characters");
        }

        if (!Groups.Contains(spec.Group, StringComparer.Ordinal))
        {
            problems.Add("group must be one of " + string.Join(", ", Groups));
        }

        if (spec.Direct != (spec.Source.Length == 0))
        {
            problems.Add("an entry has an outbox source, or is direct (identity e-mails), never both or neither");
        }

        if (!spec.Direct && spec.Audience.UserProperties.Count == 0 && spec.Audience.Roles.Count == 0 && spec.Audience.RoleProperty is null)
        {
            problems.Add("audience names nobody");
        }

        foreach (var field in spec.Fields)
        {
            if (!FieldTypes.All.Contains(field.Type, StringComparer.Ordinal) || !new[] { "general", "personal", "salary" }.Contains(field.FieldClass, StringComparer.Ordinal))
            {
                problems.Add($"field {field.Name}: unknown type or class");
            }
        }

        // S1.74b (FR-KRN-INT-02, R-1519): a webhook event carries only declared fields of the general class: no personal, salary or restricted value ever leaves.
        if (spec.Webhook && (spec.Direct || spec.Fields.Any(f => !string.Equals(f.FieldClass, "general", StringComparison.Ordinal))))
        {
            problems.Add("a webhook event is not direct and declares only fields of class general");
        }

        if (spec.Confidential && spec.Webhook)
        {
            problems.Add("a confidential event is no webhook event");
        }

        if (spec.Private && (spec.Direct || spec.Push || spec.Webhook || spec.Audited || spec.Mandatory || spec.MandatoryWhen.Count > 0 || spec.Audience.Roles.Count > 0 || spec.Audience.RoleProperty is not null))
        {
            problems.Add("a private event names its people itself and is not direct, pushed, sent to a webhook, audited or mandatory");
        }

        if (spec.PushTitle is { } title && (!spec.Push || !PushTitles.Contains(title, StringComparer.Ordinal)))
        {
            problems.Add("push_title belongs to a pushed event and is one of " + string.Join(", ", PushTitles));
        }

        var map = spec.FieldMap;
        foreach (var language in new[] { "en", "ur" })
        {
            if (!spec.Texts.TryGetValue(language, out var text) || string.IsNullOrWhiteSpace(text.Title) || string.IsNullOrWhiteSpace(text.Body))
            {
                problems.Add($"text needs a title and a body in {language}");
                continue;
            }

            foreach (var key in NotificationText.Check(text.Title, map, "in_app").Concat(NotificationText.Check(text.Body, map, "in_app")).Distinct(StringComparer.Ordinal))
            {
                problems.Add($"text {language}: {key}");
            }

            // The e-mail text (its own, or the in-app text reused) must pass the e-mail check: no personal-class value (GHR-06).
            foreach (var key in NotificationText.Check(text.MailSubject, map, "email").Concat(NotificationText.Check(text.MailBody, map, "email")).Distinct(StringComparer.Ordinal))
            {
                problems.Add($"e-mail text {language}: {key}");
            }
        }

        if (!spec.Direct && spec.LinkProperty is null && spec.LinkTemplate is null)
        {
            problems.Add("an event needs a deep link (link or link_template)");
        }

        return problems;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]*(\\.[a-z][a-z0-9_]*)+$")]
    private static partial Regex CodePattern();
}
