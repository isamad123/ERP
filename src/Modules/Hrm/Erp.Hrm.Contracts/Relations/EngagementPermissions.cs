namespace Erp.Hrm.Contracts.Relations;

/// <summary>The permissions of announcements, polls, surveys and the directory (slice S1.72c instalment 2, FR-HRM-ERL-06, -07, NTF-13).</summary>
public static class EngagementPermissions
{
    /// <summary>Writes, publishes and withdraws announcements; reads the acknowledgement tracking.</summary>
    public const string AnnouncementsManage = "hrm.announcements.manage";

    /// <summary>Reads the announcements meant for the caller and acknowledges them (baseline: every employee).</summary>
    public const string AnnouncementsRead = "hrm.announcements.read";

    /// <summary>Writes, opens and closes polls.</summary>
    public const string PollsManage = "hrm.polls.manage";

    /// <summary>Sees the polls meant for the caller and votes (baseline: every employee).</summary>
    public const string PollsVote = "hrm.polls.vote";

    /// <summary>Writes, opens and closes surveys.</summary>
    public const string SurveysManage = "hrm.surveys.manage";

    /// <summary>Reads survey and poll results (grouped, with the minimum group rule).</summary>
    public const string SurveysResults = "hrm.surveys.results";

    /// <summary>Sees the surveys that ask the caller and answers them (baseline: every employee).</summary>
    public const string SurveysRespond = "hrm.surveys.respond";

    /// <summary>Reads the staff directory of the caller's company (baseline: every employee).</summary>
    public const string DirectoryRead = "hrm.directory.read";

    /// <summary>Switch the staff directory for all employees on or off (S1.71a, R-1651).</summary>
    public const string DirectoryManage = "hrm.directory.manage";

    public static IReadOnlyList<string> HandWritten { get; } =
        [AnnouncementsManage, AnnouncementsRead, PollsManage, PollsVote, SurveysManage, SurveysResults, SurveysRespond, DirectoryRead, DirectoryManage];
}

/// <summary>Names announcements, polls and surveys share with the kernel and the web (slice S1.72c instalment 2).</summary>
public static class EngagementNames
{
    /// <summary>Sealing purposes of the holding tables (review S1.72c-2 R3, R-1570).</summary>
    public const string SurveyHoldAnswersPurpose = "hrm.survey_holds.answers";
    public const string SurveyHoldSegmentPurpose = "hrm.survey_holds.segment";
    public const string PollHoldChoicesPurpose = "hrm.poll_holds.choices";

    public const string AnnouncementAggregate = "hrm.announcements";
    public const string PollAggregate = "hrm.polls";
    public const string SurveyAggregate = "hrm.surveys";

    /// <summary>An announcement reached the person (title is never in the notice: number-free, link only).</summary>
    public const string AnnouncementEvent = "hrm.announcement.published";

    /// <summary>A reminder to acknowledge an announcement.</summary>
    public const string AnnouncementReminderEvent = "hrm.announcement.reminder";

    /// <summary>A survey asks the person.</summary>
    public const string SurveyInviteEvent = "hrm.survey.invited";

    /// <summary>A reminder to finish a survey: never reveals who answered.</summary>
    public const string SurveyReminderEvent = "hrm.survey.reminder";

    /// <summary>A poll asks the person.</summary>
    public const string PollEvent = "hrm.poll.opened";

    /// <summary>The hourly job: audience refresh, scheduled publication, reminders, expiry and closing.</summary>
    public const string DailyJob = "hrm.engagement_sync";
}
