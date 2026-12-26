using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Erp.Hrm.Contracts.Payroll;

namespace Erp.Hrm.Application.Payroll;

/// <summary>
/// Everything the engine uses to calculate one employee in one run, frozen when the snapshot is taken (slice S1.35 Build item 3, FR-HRM-PAY-31, ruling
/// Q4): the run and its period, the employment and the days it is employed in the run's pay group, its assignments, the planned non-working days, the
/// compensation rows with their lines, the salary structure rows, the components with their versions, the tables a lookup reads, the inputs of every
/// provider, the attendance policy versions behind the attendance results and each statutory calculator's own frozen data. Ids, dates, codes and
/// amounts only: never an identifier, a name or a bank number. A calculation reads nothing else, so the same snapshot gives the same result.
/// <para>S1.39b: <see cref="Scope"/> is null for an employee paid the period in full (every regular and final-settlement snapshot, so their stored form is unchanged)
/// and <see cref="PayMemberScopes.Inputs"/> for an employee of an off-cycle run paid only the run's own inputs (<see cref="PayEngine"/> then works out no recurring pay).</para>
/// </summary>
public sealed record PaySnapshot(
    string EngineVersion,
    SnapshotRun Run,
    SnapshotEmployment Employment,
    IReadOnlyList<SnapshotAssignment> Assignments,
    SnapshotDays Days,
    IReadOnlyList<SnapshotCompensation> Compensation,
    IReadOnlyList<SnapshotStructureRow> StructureRows,
    IReadOnlyList<SnapshotComponent> Components,
    IReadOnlyList<SnapshotTable> Tables,
    IReadOnlyList<PayInputItem> Inputs,
    IReadOnlyList<SnapshotPolicy> Policies,
    IReadOnlyDictionary<string, JsonElement> Statutory)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Scope { get; init; }

    /// <summary>
    /// S1.54b G8 (CR-126): the most, in percent of the employee's gross earnings, that loan installments (provider <c>loans</c>) may take in this run; whole installments,
    /// oldest first, while they fit, the rest carried forward (<see cref="PayCalculation.Deferred"/>). Null (not written, so earlier snapshots keep their stored form) when
    /// the company sets no cap.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? RecoveryCapPercent { get; init; }

    /// <summary>
    /// S1.75b (R-2064, R-2065; FR-HRM-PAY-37): the approved rates of the pay period into the run's currency, for the currencies of the employee's compensation rows that differ
    /// from it. Null (not written, so every snapshot without another currency keeps its stored form) when none differs or no rate was approved when the snapshot was taken.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SnapshotRate>? Rates { get; init; }

    /// <summary>S1.82a (CR-201): the terms of an early salary release and what its projection assumes; null (not written) for every other employee.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SnapshotEarlySalary? EarlySalary { get; init; }

    /// <summary>
    /// Whether the employee's result is not the period's pay but the run's own payment (an off-cycle run's employee, S1.39b; S1.62b: a pass-through employee; S1.82a: an early salary release,
    /// whose projected month is worked out beside the result).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool InputsOnly => Scope is PayMemberScopes.Inputs or PayMemberScopes.PassThrough or PayMemberScopes.EarlySalary;

    /// <summary>S1.62b: whether the employee's inputs are amounts worked out elsewhere, passed on unchanged (a <c>held_release</c> run): no structure, no statutory component.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PassThrough => Scope == PayMemberScopes.PassThrough;
}

/// <summary>The scope of an employee in a run (S1.39b): paid the period in full (null in the snapshot) or only the run's own inputs.</summary>
public static class PayMemberScopes
{
    public const string Inputs = "inputs";

    /// <summary>
    /// S1.62b (CR-138): the employee of a <c>held_release</c> run. Each input is an amount already worked out by a locked run (the held result's net), paid unchanged as its
    /// own line: the engine reads no structure, needs no employment day in the period, and asks no statutory calculator (tax and contributions were taken in the held run,
    /// FR-XM-05). Only snapshots that say so are worked out this way, so no earlier result changes and the engine version stays (R-735).
    /// </summary>
    public const string PassThrough = "pass_through";

    /// <summary>
    /// S1.82a (CR-201): the employee of an <c>early_salary</c> run. The engine works the whole period out as a regular run would, from the projected inputs, and pays the agreed share of its net as
    /// one line; the projected lines are kept beside the result (<see cref="PayCalculation.Projection"/>). Only snapshots that say so are worked out this way (R-735, R-2102).
    /// </summary>
    public const string EarlySalary = "early_salary";
}

/// <summary>
/// An early salary release as frozen in the snapshot (S1.82a, CR-201): the release date, the first assumed day (<paramref name="ProjectedFrom"/>), every day assumed as the shift plan says (the days
/// after the release date and earlier days with no processed result, R-2100), exactly one of the share in percent and the cap, and the component that carries the payment.
/// </summary>
public sealed record SnapshotEarlySalary(
    Guid ReleaseId, DateOnly ReleaseDate, DateOnly ProjectedFrom, IReadOnlyList<DateOnly> AssumedDays, decimal? SharePercent, decimal? CapAmount, Guid PaymentComponentId);

/// <summary>The run: its kind, company, pay group, period (dates, tax year, number), currency with its minor unit, and the rounding mode.</summary>
public sealed record SnapshotRun(
    Guid RunId, string Kind, Guid CompanyId, Guid PayGroupId, Guid PayPeriodId, int TaxYear, int PeriodNo, DateOnly PeriodStart, DateOnly PeriodEnd,
    string CurrencyCode, int CurrencyDecimals, string RoundingMode);

/// <summary>An approved rate of the pay period (S1.75b): units of the run's currency for one unit of <c>FromCurrency</c>, with the row it was read from.</summary>
public sealed record SnapshotRate(Guid RateId, string FromCurrency, decimal Rate, DateOnly RateDate);

/// <summary>An inclusive range of dates.</summary>
public sealed record DateRange(DateOnly From, DateOnly To);

/// <summary>The employment and the ranges of the period on which it is employed in the run's pay group.</summary>
public sealed record SnapshotEmployment(Guid EmploymentId, string EmployeeType, DateOnly JoiningDate, DateOnly? SeparationDate, IReadOnlyList<DateRange> Employed);

/// <summary>An assignment in force during the period (ids only; the cost allocation as stored, for the journal).</summary>
public sealed record SnapshotAssignment(
    Guid Id, DateOnly ValidFrom, DateOnly? ValidTo, Guid OrgUnitId, Guid BranchId, Guid? PositionId, Guid? GradeId, Guid? LocationId, Guid? PayGroupId, JsonElement CostAllocation);

/// <summary>
/// The plan of the period: whether it was read (only when a component counts working days) and the planned weekly-off and holiday dates
/// (from the locked attendance days, else the effective shift; a day nothing plans counts as working, R-301).
/// </summary>
public sealed record SnapshotDays(bool PlanRead, IReadOnlyList<DateOnly> NonWorking);

/// <summary>A compensation row in force during the period (its end exclusive) with the amount, percent and units of each component.</summary>
public sealed record SnapshotCompensation(Guid AssignmentId, Guid StructureId, DateOnly ValidFrom, DateOnly? ValidTo, string CurrencyCode, IReadOnlyList<SnapshotCompensationLine> Lines);

public sealed record SnapshotCompensationLine(Guid ComponentId, decimal? Amount, decimal? Percent, decimal? Units);

/// <summary>A salary structure row (component, order of evaluation, defaults) in force during the period (its end exclusive).</summary>
public sealed record SnapshotStructureRow(
    Guid Id, Guid StructureId, Guid ComponentId, int Order, decimal? DefaultAmount, decimal? DefaultPercent, bool Mandatory, string CurrencyCode, DateOnly ValidFrom, DateOnly? ValidTo);

/// <summary>A component with the versions in force during the period.</summary>
public sealed record SnapshotComponent(Guid ComponentId, string Code, string Kind, int PayslipOrder, IReadOnlyList<SnapshotVersion> Versions);

/// <summary>A component version (its end exclusive): method and what it needs, the pro-rata rule and its parameters, the flags and the tax label.</summary>
public sealed record SnapshotVersion(
    Guid VersionId, DateOnly ValidFrom, DateOnly? ValidTo, string Method, string? Formula, IReadOnlyList<Guid> Bases, string? TableCode,
    string ProRataRule, int? ProRataDivisor, string? ProRataCount, IReadOnlyDictionary<string, bool> Flags, string? TaxTreatment)
{
    /// <summary>The flag that marks a component as worked out by a statutory calculator (ruling Q2; the pack sets it).</summary>
    public const string StatutoryFlag = "statutory";

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsStatutory => Flags.TryGetValue(StatutoryFlag, out var on) && on;
}

/// <summary>The version of a table a non-statutory lookup reads, with its rows.</summary>
public sealed record SnapshotTable(string Code, Guid TableId, DateOnly ValidFrom, string Kind, IReadOnlyList<SnapshotTableRow> Rows);

public sealed record SnapshotTableRow(int Seq, decimal? Lower, decimal? Upper, decimal? FixedAmount, decimal? Rate, string? Key);

/// <summary>A policy version behind the frozen data (the attendance policy versions of the attendance results).</summary>
public sealed record SnapshotPolicy(string Type, Guid VersionId);

/// <summary>
/// Canonical form, hash and storage of a snapshot (ruling Q4): canonical JSON is the serialized snapshot with every object's keys in ordinal order
/// and no spaces; <c>snapshot_hash</c> is its SHA-256; the stored value is the canonical JSON compressed with gzip, in base64, in a small envelope.
/// </summary>
public static class PaySnapshotCodec
{
    public const string Format = "gzip-base64-v1";

    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public static byte[] Canonical(PaySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        using var doc = JsonSerializer.SerializeToDocument(snapshot, Options);
        return Canonical(doc.RootElement);
    }

    /// <summary>Any JSON value written with sorted keys and no spaces.</summary>
    public static byte[] Canonical(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            Write(writer, element);
        }

        return stream.ToArray();
    }

    public static byte[] Hash(byte[] canonical) => SHA256.HashData(canonical);

    /// <summary>The stored envelope of the canonical JSON.</summary>
    public static JsonDocument Pack(byte[] canonical)
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(canonical);
        }

        return JsonSerializer.SerializeToDocument(new { format = Format, data = Convert.ToBase64String(compressed.ToArray()) });
    }

    /// <summary>The canonical JSON in a stored envelope.</summary>
    public static byte[] Unpack(JsonDocument stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        if (stored.RootElement.GetProperty("format").GetString() != Format)
        {
            throw new InvalidDataException("Unknown snapshot format.");
        }

        using var input = new MemoryStream(Convert.FromBase64String(stored.RootElement.GetProperty("data").GetString()!));
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    public static PaySnapshot Read(byte[] canonical) => JsonSerializer.Deserialize<PaySnapshot>(canonical, Options) ?? throw new InvalidDataException("Empty snapshot.");

    private static void Write(Utf8JsonWriter w, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    w.WritePropertyName(p.Name);
                    Write(w, p.Value);
                }

                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in e.EnumerateArray())
                {
                    Write(w, item);
                }

                w.WriteEndArray();
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }
}
