using System.Text.Json;

namespace Erp.Kernel.Infrastructure.Notifications;

/// <summary>
/// The notices of confidential requests (<c>"confidential": true</c> in <c>workflow.json</c>) and of confidential matters (the same key of an entry in <c>notification-events.json</c>), slice X2,
/// R-3341: a queued message carries the mark in its payload. The message log shows that such a message was sent, never to whom, about what or with which link; the plain list, record and export
/// of the queue leave it out (<c>KernelDbContext.Conventions.cs</c>), and the change log keeps its delivery result without the person.
/// </summary>
public static class ConfidentialMessages
{
    /// <summary>The mark, as a part of the payload (<c>payload @&gt; …</c>).</summary>
    public const string Mark = """{"confidential": true}""";

    /// <summary>The events of the cases: every message of theirs is confidential, whatever its age; <c>migrate</c> sets the mark where a queued one has none.</summary>
    public const string CaseEvents = "hrm.case.";

    /// <summary>Whether the message <c>m</c> of <c>ntf.outbound_messages</c> is confidential.</summary>
    internal const string Sql = """(m.payload @> '{"confidential": true}'::jsonb)""";

    public static bool Of(NotificationEventSpec spec, JsonElement payload)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec.Confidential || (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("confidential", out var mark) && mark.ValueKind == JsonValueKind.True);
    }
}
