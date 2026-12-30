using System.Data.Common;
using System.Text.Json.Nodes;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.People;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Erp.Hrm.Infrastructure.Employments;

/// <summary>
/// The employee import type <c>hrm.employees</c> (slice S1.21b Build item 9, FR-HRM-EMP-07, -18, FR-KRN-INT-03, CR-123): one row is one new employee, written through the same hire service as the hire form, on
/// the import engine's transaction, so permission, data scope, field security, custom fields, numbering, the employee limit and the duplicate rules are the hire form's. An exact identifier match
/// stops the row; a possible match (same name and date of birth) stops it as well and, in the commit, opens the review case (the person without an employment stays so the queue has both sides to compare;
/// the engine keeps those writes). The check run takes no numbers from the series (<see cref="HrmImportMode"/>). The row reports no record: an employee is never deleted by the rollback of a batch (FR-XM-05).
/// </summary>
internal sealed class EmployeeImportWriter(HrmDbContext db, PersonService persons, EmploymentService employments) : IModuleImportWriter
{
    public const string TypeCode = "hrm.employees";
    public const string IdentifierDuplicate = PersonService.IdentifierDuplicate;
    public const string PossibleDuplicate = PersonService.PossibleDuplicates;
    public const string LookupUnknown = "errors.import.lookup_unknown";

    private static readonly (string Suffix, string Column)[] Columns =
    [
        ("firstName", "first_name"), ("middleName", "middle_name"), ("lastName", "last_name"), ("nameLocal", "name_local"), ("gender", "gender"), ("dateOfBirth", "date_of_birth"),
        ("fatherOrSpouseName", "father_or_spouse_name"), ("identifiers[0].kind", "identifier_kind"), ("identifiers[0].countryCode", "identifier_country"), ("identifiers[0].value", "identifier_value"),
        ("contacts[0].kind", "contact_kind"), ("contacts[0].value", "contact_value"), ("orgUnitId", "org_unit"), ("branchId", "branch"), ("title", "title"), ("joiningDate", "joining_date"),
        ("employeeType", "employee_type"), ("reasonCode", "reason_code"), ("companyId", "company"), ("managerEmploymentId", "manager_employee_no"), ("payGroupId", "pay_group"),
        ("locationId", "location"), ("costAllocation", "cost_centre"), ("expectedEndDate", "expected_end_date"),
    ];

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
        var company = Guid.TryParse(Text(v, "companyId"), out var c) ? c : (Guid?)null;
        Guid? manager = null;
        if (Text(v, "managerEmployeeNo") is { } managerNo)
        {
            manager = await db.Set<Employment>().AsNoTracking().Where(e => e.CompanyId == company && e.EmployeeNo == managerNo && (e.Status == "active" || e.Status == "on_notice" || e.Status == "pre_joining"))
                .Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (manager is null)
            {
                return ModuleImportOutcome.Failed(new ModuleImportError("manager_employee_no", LookupUnknown));
            }
        }

        var request = Person(v, duplicates: null);
        var probe = await persons.ProbeDuplicatesAsync(request, ct).ConfigureAwait(false);
        if (probe.ExactIdentifier)
        {
            return ModuleImportOutcome.Failed(new ModuleImportError("identifier_value", IdentifierDuplicate));
        }

        if (probe.PossibleMatches > 0)
        {
            var problem = new ModuleImportError(null, PossibleDuplicate);
            if (row.DryRun)
            {
                return ModuleImportOutcome.Failed(problem);
            }

            // The person is saved with an open review case against each possible match; the row stays an error row and waits for the review.
            var made = await persons.CreateAsync(Person(v, duplicates: "review"), "import", ct).ConfigureAwait(false);
            return made.Outcome == PeopleOutcome.Created ? ModuleImportOutcome.FailedKeeping(problem) : Refused(made);
        }

        var assignment = v["assignment"] as JsonObject;
        var hire = new HireRequest
        {
            Person = request,
            CompanyId = company,
            EmployeeType = Text(v, "employeeType"),
            JoiningDate = Date(v, "joiningDate"),
            ExpectedEndDate = Date(v, "expectedEndDate"),
            ReasonCode = Text(v, "reasonCode"),
            Assignment = new AssignmentInput
            {
                OrgUnitId = Guid.TryParse(Text(assignment, "orgUnitId"), out var unit) ? unit : null,
                BranchId = Guid.TryParse(Text(assignment, "branchId"), out var branch) ? branch : null,
                Title = Text(assignment, "title"),
                ManagerEmploymentId = manager,
                LocationId = Guid.TryParse(Text(assignment, "locationId"), out var location) ? location : null,
                // One cost centre takes the whole cost (R-3838); a split is entered on the page.
                CostAllocation = Text(v, "costCentre") is { } centre ? [new CostShareInput { CostCenterRef = centre, Percent = 100m }] : null,
                PayGroupId = Guid.TryParse(Text(assignment, "payGroupId"), out var payGroup) ? payGroup : null, // S1.87: optional, so older files keep working
            },
        };
        var result = await employments.HireAsync(hire, ct).ConfigureAwait(false);
        return result.Outcome == PeopleOutcome.Created ? ModuleImportOutcome.Done("created") : Refused(result);
    }

    private static CreatePersonRequest Person(JsonObject v, string? duplicates)
    {
        var person = v["person"] as JsonObject;
        var kind = Text(v, "identifierKind");
        var country = Text(v, "identifierCountry")?.ToUpperInvariant();
        if (country is null && kind is not null)
        {
            // A kind issued by one country needs no country in the file.
            var countries = PeopleCatalogue.Default.IdentifierKinds.Where(k => string.Equals(k.Code, kind, StringComparison.Ordinal) && k.Country != "*").Select(k => k.Country).Distinct().ToList();
            country = countries.Count == 1 ? countries[0] : null;
        }

        return new CreatePersonRequest
        {
            FirstName = Text(person, "firstName"),
            MiddleName = Text(person, "middleName"),
            LastName = Text(person, "lastName"),
            NameLocal = Text(person, "nameLocal"),
            FatherOrSpouseName = Text(person, "fatherOrSpouseName"),
            Gender = Text(person, "gender"),
            DateOfBirth = Date(person, "dateOfBirth"),
            Identifiers = [new IdentifierInput { Kind = kind, CountryCode = country, Value = Text(v, "identifierValue") }],
            Contacts = Text(v, "contactValue") is { } contact ? [new ContactInput { Kind = Text(v, "contactKind") ?? DefaultContactKind(contact), Value = contact, IsPrimary = true }] : null,
            Duplicates = duplicates,
        };
    }

    private static string DefaultContactKind(string value) => value.Contains('@', StringComparison.Ordinal) ? "email_personal" : "mobile";

    /// <summary>The refusal of a service as row errors: each field problem next to its template column, a general one without a column.</summary>
    private static ModuleImportOutcome Refused(PeopleResult result)
    {
        if (result.FieldErrors is { Count: > 0 } fields)
        {
            return ModuleImportOutcome.Failed([.. fields.SelectMany(f => f.Value.Select(message => new ModuleImportError(ColumnOf(f.Key), message)))]);
        }

        return ModuleImportOutcome.Failed(new ModuleImportError(null, result.Error ?? "errors.import.row_failed"));
    }

    private static string? ColumnOf(string field)
    {
        var last = field.StartsWith("identifiers[", StringComparison.Ordinal) || field.StartsWith("contacts[", StringComparison.Ordinal) ? field : field[(field.LastIndexOf('.') + 1)..];
        foreach (var (suffix, column) in Columns)
        {
            if (string.Equals(last, suffix, StringComparison.OrdinalIgnoreCase) || (last.Length > suffix.Length && last.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && last[^(suffix.Length + 1)] == '.'))
            {
                return column;
            }
        }

        return null;
    }

    private static string? Text(JsonObject? node, string name) => node?[name]?.GetValue<string>() is { } t && !string.IsNullOrWhiteSpace(t) ? t.Trim() : null;

    private static DateOnly? Date(JsonObject? node, string name) => DateOnly.TryParseExact(Text(node, name), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : null;

    /// <summary>Points the HR context at the import engine's connection and transaction (the way the module's approval handlers do), again when the engine started a new transaction (the check run restarts it every few hundred rows).</summary>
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

/// <summary>Registers the employee import type: its manifest, the writer and the services it runs (both hosts; the worker runs the import jobs).</summary>
public static class EmployeeImportServices
{
    /// <summary>The HR module's import types (embedded <c>Access/imports.json</c>).</summary>
    public static string ImportManifest { get; } = Embedded("Erp.Hrm.Infrastructure.Access.imports.json");

    public static IServiceCollection AddHrmEmployeeImport(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(new ImportManifestSource(ImportManifest));
        services.TryAddScoped<PersonMerger>();
        services.TryAddScoped<PersonService>();
        services.TryAddScoped<IPersonService>(sp => sp.GetRequiredService<PersonService>());
        services.TryAddScoped<EmploymentService>();
        services.TryAddScoped<BatchApproval>(); // the employment service's dependency (review S1.73a M1); closed in every import
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IModuleImportWriter, EmployeeImportWriter>());
        return services;
    }

    private static string Embedded(string name)
    {
        using var stream = typeof(EmployeeImportServices).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name + " is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
