using System.Data.Common;
using System.Text.Json.Nodes;

namespace Erp.Kernel.Contracts.Itg;

/// <summary>A row as the import engine hands it to a module's writer (CR-123): field values by the write request's property names (camelCase) after mapping, transformation and lookups. <see cref="DryRun"/> is the validation run, whose transaction is rolled back; <see cref="KnownKeys"/> the keys of rows that were fine earlier in that run; <see cref="BatchId"/> the import batch the row belongs to (<c>itg.import_batches</c>; additive, S1.86, CR-212), for a module that keeps where a record came from.</summary>
public sealed record ModuleImportRow(int RowNumber, JsonObject Values, bool DryRun, IReadOnlySet<string>? KnownKeys, Guid? BatchId = null);

/// <summary>One problem of a row; <see cref="Message"/> is a localization key.</summary>
public sealed record ModuleImportError(string? Field, string Message);

/// <summary>A record a module's writer wrote. A type whose records must never be deleted by a rollback (FR-XM-05) reports none.</summary>
public sealed record ModuleImportRecord(string Table, Guid Id);

/// <summary>
/// What a module's writer did with a row. <see cref="Action"/> is <c>created</c> or <c>updated</c>. <see cref="KeepsWrites"/> asks the engine to keep what the writer wrote although the row has
/// errors (a possible-duplicate review case of an employee row, FR-HRM-EMP-18): the row still counts as an error row and its errors go to the error file; honoured in the commit only, a check run is rolled back anyway.
/// </summary>
public sealed record ModuleImportOutcome(IReadOnlyList<ModuleImportError> Errors, string? Action, IReadOnlyList<ModuleImportRecord> Records, bool KeepsWrites = false)
{
    public bool Ok => Errors.Count == 0;

    public static ModuleImportOutcome Done(string action, params ModuleImportRecord[] records) => new([], action, records);

    public static ModuleImportOutcome Failed(params ModuleImportError[] errors) => new(errors, null, []);

    /// <summary>Errors, with the writes of the row kept (commit only).</summary>
    public static ModuleImportOutcome FailedKeeping(params ModuleImportError[] errors) => new(errors, null, [], true);
}

/// <summary>
/// A module's writer for an import type of its own (CR-123, R-174): declared by the type's <c>writer</c> in the module's <c>Access/imports.json</c> and registered by the module in both hosts. The engine
/// calls it inside its own database transaction (a check run rolls it back, the commit keeps it) and hands that transaction over: the module points its own data context at the connection and
/// transaction (the way the module's approval handlers already do) so its rows commit or roll back with the batch. A writer never throws for a bad row; it returns the errors. A writer that has already
/// allocated gap-allowed numbers must not do so in a check run.
/// </summary>
public interface IModuleImportWriter
{
    /// <summary>The <c>writer</c> code of the import type.</summary>
    string Code { get; }

    Task<ModuleImportOutcome> WriteAsync(ModuleImportRow row, Guid? existingId, DbTransaction transaction, CancellationToken cancellationToken);
}

/// <summary>
/// Who reads the rows of an uploaded file again (review S1.86 M2): the problem file of a batch repeats them, amounts included. A type whose rows hold sensitive values registers one, in the API host.
/// The person who uploaded the file reads all of it; anybody else a row only when this check allows it, by the permission, data scope and field rules of the module's own page. Every problem file of
/// such a type is written to the access log. A type without one follows the engine's rule alone (the read permission of the type and the batch's company).
/// </summary>
public interface IModuleImportRowAccess
{
    /// <summary>The code of the import type.</summary>
    string Code { get; }

    /// <summary>The table and the sensitive fields the access log names.</summary>
    string Resource { get; }

    IReadOnlyList<string> Fields { get; }

    /// <summary>For each row (cell texts by column name of the type, after the template's transformations) whether the caller may read it. A row whose record cannot be found is not readable.</summary>
    Task<IReadOnlyList<bool>> MayReadAsync(IReadOnlyList<IReadOnlyDictionary<string, string?>> rows, CancellationToken cancellationToken);
}
