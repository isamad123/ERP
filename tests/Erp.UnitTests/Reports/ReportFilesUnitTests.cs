using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using System.Text.Json.Serialization;
using Erp.Hrm.Infrastructure.Reports;

namespace Erp.UnitTests.Reports;

/// <summary>The files of the reports (G35, R-3941; FR-ADM-DAT-04): every row class of the attendance, leave, task and recruitment reports is read, so a new column cannot bring back an internal number or a time without its zone.</summary>
public sealed class ReportFilesUnitTests
{
    private static readonly string[] Folders = ["Attendance.Reports", "Leave.Reports", "Tasks.Reports", "Recruitment"];

    /// <summary>Identifiers that no page and no heading offers: they link rows and are never a column of a file somebody chooses.</summary>
    private static readonly HashSet<string> NeverOffered = new(StringComparer.Ordinal)
    {
        "companyId", "employmentId", "dayId", "shiftId", "eventId", "deviceId", "supersedesEventId", "exceptionId", "attendanceDayId", "overtimeId", "siteId", "requestId", "dutyId", "leaveTypeId", "stageId",
    };

    private static IEnumerable<(string Row, string Column, Type Kind)> Columns() =>
        typeof(ReportFileColumns).Assembly.GetTypes()
            .Where(t => t.IsClass && t.Name.EndsWith("Row", StringComparison.Ordinal) && Folders.Any(f => t.Namespace == "Erp.Hrm.Infrastructure." + f) && t.GetProperties().Any(p => p.GetCustomAttribute<ColumnAttribute>() is not null))
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
                .Select(p => (t.Name, char.ToLowerInvariant(p.Name[0]) + p.Name[1..], Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType)));

    [Fact]
    public void G35_B168_every_moment_of_a_report_row_is_written_in_the_time_of_the_company()
    {
        var moments = Columns().Where(c => c.Kind == typeof(DateTimeOffset) && c.Row is not ("TaskRow" or "SubmissionRow")).ToList(); // those two are never answered as they are: the report picks its columns
        Assert.True(moments.Count >= 15, $"only {moments.Count} moments found");
        Assert.All(moments, c => Assert.True(ReportFileColumns.Moments.Contains(c.Column), $"{c.Row}.{c.Column} is a moment: add it to ReportFileColumns.Moments"));
        Assert.DoesNotContain(Columns(), c => c.Kind != typeof(DateTimeOffset) && ReportFileColumns.Moments.Contains(c.Column));
    }

    [Fact]
    public void G35_B168_every_identifier_of_an_attendance_or_leave_row_has_a_name_in_the_file_or_is_never_offered()
    {
        var ids = Columns().Where(c => c.Kind == typeof(Guid) || c.Kind == typeof(Guid[])).Where(c => c.Row is not ("TaskRow" or "SubmissionRow" or "ActivityRow" or "EventRow"))
            .Where(c => c.Column is not ("hiringManagerEmploymentId" or "requisitionId")).ToList(); // the first is never answered; the second is shown as the number of the request
        Assert.True(ids.Count >= 40, $"only {ids.Count} identifiers found");
        Assert.All(ids, c => Assert.True(ReportFileColumns.Records.ContainsKey(c.Column) || NeverOffered.Contains(c.Column), $"{c.Row}.{c.Column} is an identifier: give it a name in ReportFileColumns.Records"));
    }
}
