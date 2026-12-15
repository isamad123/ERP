using System.Data.Common;
using System.Globalization;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Tasks;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Erp.Hrm.Infrastructure.Tasks;

/// <summary>
/// The task import type <c>hrm.tasks</c> (slice S1.67b item 17 of the data build; FR-HRM-TFA-12, KRN-INT-03; R-1058): one row is one task made and given to one employee (by
/// employee number), through the same task services as the screens, on the import engine's transaction, so permission, data scope, custom fields, the cross-company rule,
/// the assignment checks and the numbering are the screens'. A row whose assignment is refused leaves no draft behind (its own savepoint). The check run takes no number
/// from the series (<see cref="HrmImportMode"/>) and is rolled back. A due date without a time means the end of that day in the company's time zone.
/// </summary>
internal sealed class TaskImportWriter(HrmDbContext db, ITaskService tasks, EmploymentApplier applier) : IModuleImportWriter
{
    public const string TypeCode = "hrm.tasks";
    public const string LookupUnknown = "errors.import.lookup_unknown";
    public const string DatesInvalid = "errors.hrm.task.import_dates";

    private static readonly string[] Current = ["active", "on_notice"];

    public string Code => TypeCode;

    public async Task<ModuleImportOutcome> WriteAsync(ModuleImportRow row, Guid? existingId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(transaction);
        await AttachAsync(transaction, cancellationToken).ConfigureAwait(false);
        try
        {
            using var check = HrmImportMode.Checking(row.DryRun);
            return await RunAsync(row, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private async Task<ModuleImportOutcome> RunAsync(ModuleImportRow row, CancellationToken ct)
    {
        var v = row.Values;
        if (!Guid.TryParse(Text(v, "companyId"), out var company))
        {
            return ModuleImportOutcome.Failed(new ModuleImportError("company", LookupUnknown));
        }

        var assignee = await EmploymentAsync(company, Text(v, "employeeNo"), ct).ConfigureAwait(false);
        if (assignee is null)
        {
            return ModuleImportOutcome.Failed(new ModuleImportError("employee_no", LookupUnknown));
        }

        Guid? reviewer = null;
        if (Text(v, "reviewerEmployeeNo") is { } reviewerNo)
        {
            reviewer = await EmploymentAsync(company, reviewerNo, ct).ConfigureAwait(false);
            if (reviewer is null)
            {
                return ModuleImportOutcome.Failed(new ModuleImportError("reviewer_employee_no", LookupUnknown));
            }
        }

        var zone = await applier.ZoneAsync(company, ct).ConfigureAwait(false);
        if (!TryDue(Date(v, "dueDate"), Text(v, "dueTime"), zone, out var dueAt))
        {
            return ModuleImportOutcome.Failed(new ModuleImportError("due_time", DatesInvalid));
        }

        var write = new TaskWrite(company, Text(v, "typeCode"), Text(v, "templateCode"), Text(v, "title"), Text(v, "description"), null, null, Text(v, "priority"), Date(v, "startDate"), dueAt,
            null, null, null, null, reviewer is null ? null : "named", reviewer, null, null, null, null, null, null, null, null, null);

        // Its own savepoint: a refused assignment must not leave the draft behind.
        await using var savepoint = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false);
        var made = await tasks.CreateAsync(write, ct).ConfigureAwait(false);
        if (made.Outcome != PeopleOutcome.Created)
        {
            await savepoint.RollbackAsync(ct).ConfigureAwait(false);
            return Refused(made);
        }

        var id = ((JsonNode?)System.Text.Json.JsonSerializer.SerializeToNode(made.Body, System.Text.Json.JsonSerializerOptions.Web))?["id"]?.GetValue<Guid>() ?? Guid.Empty;
        var assigned = await tasks.AssignAsync(id, new TaskAssignment([new TaskAssigneeWrite("employee", assignee)], null), ct).ConfigureAwait(false);
        if (assigned.Outcome != PeopleOutcome.Done)
        {
            await savepoint.RollbackAsync(ct).ConfigureAwait(false);
            return Refused(assigned);
        }

        await savepoint.CommitAsync(ct).ConfigureAwait(false);
        return ModuleImportOutcome.Done("created");
    }

    private async Task<Guid?> EmploymentAsync(Guid company, string? employeeNo, CancellationToken ct) =>
        employeeNo is null ? null : await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && e.EmployeeNo == employeeNo && Current.Contains(e.Status))
            .Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    private static bool TryDue(DateOnly? date, string? time, TimeZoneInfo zone, out DateTimeOffset dueAt)
    {
        dueAt = default;
        if (date is not { } day)
        {
            return false;
        }

        var clock = TimeOnly.MaxValue.AddMinutes(0);
        if (time is not null)
        {
            if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return false;
            }

            clock = parsed;
        }
        else
        {
            clock = new TimeOnly(23, 59);
        }

        var local = DateTime.SpecifyKind(day.ToDateTime(clock), DateTimeKind.Unspecified);
        dueAt = new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
        return true;
    }

    /// <summary>The refusal of a service as row errors: each field problem next to its template column, a general one without a column.</summary>
    private static ModuleImportOutcome Refused(PeopleResult result)
    {
        if (result.FieldErrors is { Count: > 0 } fields)
        {
            return ModuleImportOutcome.Failed([.. fields.SelectMany(f => f.Value.Select(message => new ModuleImportError(ColumnOf(f.Key), message)))]);
        }

        return ModuleImportOutcome.Failed(new ModuleImportError(null, result.Error ?? "errors.import.row_failed"));
    }

    private static string? ColumnOf(string field) => field switch
    {
        "companyId" => "company",
        "typeCode" => "type_code",
        "templateCode" => "template_code",
        "title" => "title",
        "description" => "description",
        "priority" => "priority",
        "startDate" => "start_date",
        "dueAt" => "due_date",
        "assignees" => "employee_no",
        "reviewerEmploymentId" => "reviewer_employee_no",
        _ => null,
    };

    private static string? Text(JsonObject? node, string name) => node?[name]?.GetValue<string>() is { } t && !string.IsNullOrWhiteSpace(t) ? t.Trim() : null;

    private static DateOnly? Date(JsonObject? node, string name) =>
        DateOnly.TryParseExact(Text(node, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>Points the HR context at the import engine's connection and transaction (the way the employee import does).</summary>
    private async Task AttachAsync(DbTransaction transaction, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is { } current && ReferenceEquals(current.GetDbTransaction(), transaction))
        {
            return;
        }

        if (db.Database.CurrentTransaction is not null)
        {
            await db.Database.UseTransactionAsync(null, ct).ConfigureAwait(false);
        }

        if (!ReferenceEquals(db.Database.GetDbConnection(), transaction.Connection))
        {
            db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        }

        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
    }
}
