namespace Erp.Hrm.Contracts.Relations;

/// <summary>The permissions of the HR helpdesk and knowledge base (slice S1.72c, FR-HRM-ERL-05, -08).</summary>
public static class HelpdeskPermissions
{
    /// <summary>Queues, categories, routing and canned responses; sees every ticket of the company.</summary>
    public const string Manage = "hrm.helpdesk.manage";

    /// <summary>Answers the tickets of the queues the caller is an agent of.</summary>
    public const string Agent = "hrm.helpdesk.agent";

    /// <summary>Raises requests and reads, answers and rates one's own tickets (baseline: every employee).</summary>
    public const string ReadOwn = "hrm.helpdesk.read_own";

    /// <summary>The helpdesk reports (volume, ageing, service-level hit rate, satisfaction).</summary>
    public const string Reports = "hrm.helpdesk.reports";

    /// <summary>Writes and publishes knowledge-base articles.</summary>
    public const string KbManage = "hrm.kb.manage";

    /// <summary>Reads the articles meant for the caller (baseline: every employee).</summary>
    public const string KbRead = "hrm.kb.read";

    public static IReadOnlyList<string> HandWritten { get; } = [Manage, Agent, ReadOwn, Reports, KbManage, KbRead];
}

/// <summary>Names the helpdesk shares with the kernel and the web (slice S1.72c).</summary>
public static class HelpdeskNames
{
    public const string NumberType = "hrm.ticket_no";
    public const string MessagePurpose = "hrm.helpdesk_messages.body";
    public const string RatingPurpose = "hrm.helpdesk_ratings.comment";
    public const string AggregateType = "hrm.helpdesk_tickets";

    /// <summary>The file owner of a ticket (G14).</summary>
    public const string TicketFiles = "hrm.helpdesk_tickets";

    /// <summary>An agent answered or the ticket moved: tells the requester (number and link only, never the text).</summary>
    public const string UpdatedEvent = "hrm.helpdesk.updated";

    /// <summary>The requester wrote on a ticket: tells the agents of its queue.</summary>
    public const string RequesterEvent = "hrm.helpdesk.requester_replied";

    /// <summary>A new ticket arrived in a queue: tells its agents.</summary>
    public const string NewEvent = "hrm.helpdesk.new_ticket";

    /// <summary>A service-level deadline was missed (once per deadline): tells the agents and the assignee.</summary>
    public const string BreachEvent = "hrm.helpdesk.sla_missed";

    /// <summary>The job that announces missed deadlines and closes resolved tickets nobody answered (hourly).</summary>
    public const string SlaJob = "hrm.helpdesk_sla";
}
