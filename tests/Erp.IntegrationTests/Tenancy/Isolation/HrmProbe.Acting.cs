namespace Erp.IntegrationTests.Tenancy.Isolation;

/// <summary>
/// S1.84c (R-2600, R-2601; FR-KRN-IAM-12): a right counts for the records of the role that gives it. The request that works for the ordinary caller is sent first by somebody whose own right for
/// it covers other records (<see cref="Infrastructure.ActsElsewhere"/>), and is refused or shows nothing. Every HR endpoint is asked, a new one too.
/// </summary>
public sealed partial class HrmProbe
{
    /// <summary>Endpoints that serve everybody who holds the right, with the reason. Adding one is a security decision for the review.</summary>
    private static readonly Dictionary<string, string> ServesTheHolder = new(StringComparer.Ordinal)
    {
        ["GET /api/hrm/attendance/my-day"] = Own,
        ["GET /api/hrm/attendance/my-journey"] = Own,
        ["GET /api/hrm/attendance/my-kiosk-pin"] = Own,
        ["POST /api/hrm/attendance/my-kiosk-pin"] = Own,
        ["GET /api/hrm/attendance/my-locations"] = Own,
        ["GET /api/hrm/attendance/my-location-exceptions"] = Own,
        ["GET /api/hrm/attendance/location-notice"] = Own,
        ["POST /api/hrm/attendance/location-notice/acknowledge"] = Own,
        ["POST /api/hrm/attendance/location-exceptions/{id:guid}/resubmit"] = Own,
        ["POST /api/hrm/attendance/punch"] = Own,
        ["POST /api/hrm/attendance/overtime-entries/{id:guid}/allow"] = Item,
        ["POST /api/hrm/attendance/qr-punch"] = Own,
        ["POST /api/hrm/attendance/mobile-punches"] = Own,
        ["POST /api/hrm/pay-inputs/waiting/{requestId:guid}/take-back"] = Own, // only what the caller asked for themselves (R-3415)
        ["GET /api/hrm/trails/my"] = Own,
        ["GET /api/hrm/trails/my/day"] = Own,
        ["POST /api/hrm/trails/my/decision"] = Own,
        ["POST /api/hrm/trails/points"] = Own,
        ["GET /api/hrm/trails/use"] = Own,
        ["POST /api/hrm/trails/use/acknowledge"] = Own,
        ["POST /api/hrm/check-ins"] = Own,
        ["POST /api/hrm/check-ins/{id:guid}/change"] = Own,
        ["POST /api/hrm/feedback"] = Own,
        ["GET /api/hrm/feedback/colleagues"] = "names the caller's own company's colleagues only, for the feedback they give themselves (R-3270)",
        ["POST /api/hrm/letters/requests"] = Own,
        ["POST /api/hrm/letters/{id:guid}/acknowledge"] = Own,
        ["GET /api/hrm/policy-publications/mine"] = Own,
        ["POST /api/hrm/policy-publications/{id:guid}/acknowledge"] = Own,
        ["GET /api/hrm/expense-claims/{id:guid}/detail"] = Own,
        ["GET /api/hrm/expense-claims/new-context"] = Own,
        ["POST /api/hrm/expense-claims/{id:guid}/line-decisions"] = Step,
        ["POST /api/hrm/travel-requests/{id:guid}/advance-decision"] = Step,
        ["GET /api/hrm/timesheets/{id:guid}"] = Own,
        ["GET /api/hrm/employments/{id:guid}/task-activity"] = Own,
        ["POST /api/hrm/loan-change-requests"] = Own,
        ["POST /api/hrm/card-statements/read-file"] = "reads the file sent and names no record",
        ["POST /api/hrm/report-catalogue/{code}/clone"] = "a saved view of the person",
        ["GET /api/hrm/employments/{id:guid}/payslips"] = "a list: without the right it is empty (S1.40b)",
        ["POST /api/hrm/attendance/location-use/acknowledge"] = Own,
        ["GET /api/hrm/attendance/exceptions"] = "each part of the list by its own right (punches of unknown people: hrm.unmapped_punches.read)",
        ["POST /api/hrm/attendance/events"] = "an answer for each punch: refused for a person the right does not cover",
        ["POST /api/hrm/policies/pack-impact"] = "a policy of a company the right does not cover is counted, never shown",
        ["GET /api/hrm/recruitment/choices"] = "the kinds of job and the names of the customer's own templates, which belong to no company; no text and no record (G15)",
        ["GET /api/hrm/recruitment/applications/{id:guid}/scorecards"] = "the application's interviewers, and who reads all scores with a right of their own",
        ["GET /api/hrm/case-types/raisable"] = Own,
        ["GET /api/hrm/assets/my-bookings"] = Own,
        ["POST /api/hrm/assets/bookings/{id:guid}/cancel"] = Own,
        ["POST /api/hrm/assets/my/{id:guid}/acknowledge"] = Own,
        ["POST /api/hrm/assets/my/{id:guid}/return-request"] = Own,
        ["GET /api/hrm/checklist-tasks"] = Item,
        ["POST /api/hrm/checklist-tasks/{id:guid}/claim"] = Item,
        ["POST /api/hrm/checklist-tasks/{id:guid}/start-form"] = Own,
        ["POST /api/hrm/checklist-tasks/{id:guid}/done"] = Item,
        ["POST /api/hrm/checklist-tasks/{id:guid}/not-applicable"] = Item,
        ["GET /api/hrm/tasks"] = WorkTasks,
        ["GET /api/hrm/tasks/{id:guid}"] = WorkTasks,
        ["PUT /api/hrm/tasks/{id:guid}"] = WorkTasks,
        ["GET /api/hrm/tasks/{id:guid}/history"] = WorkTasks,
        ["GET /api/hrm/tasks/{id:guid}/visibility"] = WorkTasks,
        ["GET /api/hrm/tasks/{id:guid}/submissions"] = WorkTasks,
        ["GET /api/hrm/tasks/{id:guid}/my-locations"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/acknowledge"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/start"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/progress"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/cannot-perform"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/checkpoints/{checkpointId:guid}/complete"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/submit"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/rework"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/comments"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/hold"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/resume"] = WorkTasks,
        ["POST /api/hrm/tasks/{id:guid}/cancel"] = WorkTasks,
        ["GET /api/hrm/engagement/my/announcements"] = Own,
        ["POST /api/hrm/engagement/my/announcements/{id:guid}/acknowledge"] = Own,
        ["GET /api/hrm/engagement/my/surveys"] = Own,
        ["POST /api/hrm/engagement/my/surveys/{id:guid}/respond"] = Own,
        ["POST /api/hrm/engagement/my/polls/{id:guid}/vote"] = Own,
        ["GET /api/hrm/helpdesk/my-tickets"] = Own,
        ["POST /api/hrm/helpdesk/tickets/{id:guid}/messages"] = "the person who wrote the ticket, and who works in its queue (R-2602)",
        ["GET /api/hrm/helpdesk/kb"] = "published articles whose audience names the reader (S1.72c)",
        ["GET /api/hrm/mobile-reports/{code}"] = "counts of the customer's phones; no row names a person (S1.69d)",
        ["GET /api/hrm/engagement/my/polls"] = Own,
        ["GET /api/hrm/helpdesk/categories"] = Own,
        ["GET /api/hrm/helpdesk/suggestions"] = "published articles whose audience names the reader (S1.72c)",
        ["GET /api/hrm/helpdesk/kb/by-code/{code}"] = "published articles whose audience names the reader (S1.72c)",
        ["POST /api/hrm/helpdesk/kb/by-code/{code}/vote"] = Own,
        ["POST /api/hrm/helpdesk/tickets"] = Own,
        ["GET /api/hrm/helpdesk/tickets/{id:guid}"] = "the person who wrote the ticket, and who works in its queue (R-2602)",
        ["POST /api/hrm/helpdesk/tickets/{id:guid}/rating"] = Own,
        ["GET /api/hrm/recruitment/interviews/{id:guid}"] = Interviewer,
        ["POST /api/hrm/recruitment/interviews/{id:guid}/respond"] = Interviewer,
        ["PUT /api/hrm/recruitment/scorecards/{id:guid}"] = Interviewer,
        ["POST /api/hrm/recruitment/scorecards/{id:guid}/submit"] = Interviewer,
        ["GET /api/hrm/leave/reports/{code}"] = Report,
        ["GET /api/hrm/recruitment/interviews/{id:guid}/calendar"] = Interviewer,
        ["GET /api/hrm/recruitment/my/scorecards"] = Interviewer,
        ["GET /api/hrm/recruitment/reports/{code}"] = Report,
        ["GET /api/hrm/task-types"] = Setup,
        ["GET /api/hrm/task-types/{id:guid}"] = Setup,
        ["GET /api/hrm/task-templates"] = Setup,
        ["GET /api/hrm/task-templates/{id:guid}"] = Setup,
        ["GET /api/hrm/learning/team"] = "enrolments and records each by their own right",
        ["GET /api/hrm/performance/my"] = Own,
        ["GET /api/hrm/performance/my-reviews"] = Own,
        ["GET /api/hrm/performance/assignments/{id:guid}/form"] = Own,
        ["PUT /api/hrm/performance/assignments/{id:guid}/answers"] = Own,
        ["POST /api/hrm/performance/assignments/{id:guid}/submit"] = Own,
        ["POST /api/hrm/performance/assignments/{id:guid}/decline"] = Own,
        ["POST /api/hrm/performance/participants/{id:guid}/acknowledge"] = Own,
        ["GET /api/hrm/recruitment/scorecards/{id:guid}"] = Interviewer,
        ["GET /api/hrm/hr-reports/{code}"] = Report,
        ["GET /api/hrm/hr-dashboard"] = Report,
        ["GET /api/hrm/attendance/reports/{code}"] = Report,
        ["GET /api/hrm/attendance/dashboard"] = Report,
        ["GET /api/hrm/attendance/dashboard/people"] = Report,
        ["GET /api/hrm/attendance/dashboard/location-people"] = Report,
    };

    internal static IEnumerable<string> ReviewedForEveryHolder => ServesTheHolder.Keys;

    private const string Own = "the person's own record, asked by the person's user";
    private const string Interviewer = "the interviewer's own interview and card (S1.66b); everybody else by the right for the application";
    private const string Setup = "read by everybody who works with tasks in the company: any of four rights for it (S1.67a)";
    private const string Item = "the item waits for this person (S1.25a)";

    private const string Step = "the running step of the approval asks this person, and nobody else is served (X3, R-3349)";
    private const string WorkTasks = "the task's own people: who made it, who gave it and who does it (S1.67a)";
    private const string Report = "a report shows the rows the reading right of its table covers (S1.30b, S1.51a)";

    /// <summary>What the member of a case may do comes from the case, never from a role (S1.72a): this "permission" is given by nobody.</summary>
    private const string CaseMember = "hrm.cases.member_access";

    internal static bool RightAsked(ApiEndpoint endpoint) =>
        !endpoint.Pattern.StartsWith("/api/hrm/me/", StringComparison.Ordinal) && !endpoint.Pattern.StartsWith("/api/hrm/my/", StringComparison.Ordinal) && !ServesTheHolder.ContainsKey(endpoint.Key)
        && endpoint.HrmPermission != CaseMember;

    /// <summary>What is wrong when the first answer is set beside the ordinary caller's answer to the same request; null when the right was asked for the record.</summary>
    private static string? RightMissing(ApiEndpoint endpoint, Reply first, Reply own, string sent, IReadOnlyCollection<string> markers)
    {
        var status = (int)first.Status;
        if (status is < 200 or >= 300 && status < 500)
        {
            return null;
        }

        var shown = markers.Any(m => !sent.Contains(m, StringComparison.OrdinalIgnoreCase) && first.Body.Contains(m, StringComparison.OrdinalIgnoreCase));
        var full = markers.Any(m => !sent.Contains(m, StringComparison.OrdinalIgnoreCase) && own.Body.Contains(m, StringComparison.OrdinalIgnoreCase));
        var record = endpoint.Pattern.Contains('{', StringComparison.Ordinal);
        return status < 500 && endpoint.Method == "GET" && !shown && (first.Body != own.Body || (!record && !full))
            ? null // an empty answer
            : $"{endpoint} [the caller's right covers other records]: answered {status}. Ask {endpoint.HrmPermission} for the record (IDataScopeFilter.AllowsActionAsync or ApplyActionAsync, ICallerAccess.CoversCompanyAsync). {Short(first.Body)}";
    }
}
