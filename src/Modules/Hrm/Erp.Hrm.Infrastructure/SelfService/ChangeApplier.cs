using System.Text.Json;
using Erp.Hrm.Application.SelfService;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.SelfService;

/// <summary>
/// Checks and applies the changes an employee asks for (slice S1.26a; FR-HRM-EMP-08), for the person of the caller's own employment only. One code path serves a
/// direct change (applied when it is asked for) and an approved one (applied by the deciding transaction), so the two never differ. The rules are those of the
/// person services' sections (same code lists, same address history); the approver needs no right to edit people, since what they approve is the employee's own request.
/// Nothing is saved here: the caller saves in its own transaction.
/// </summary>
internal sealed class ChangeApplier(HrmDbContext db)
{
    public const string Required = PersonService.Required;
    public const string UnknownCode = PersonService.UnknownCode;
    public const string ObjectRequired = PersonService.ObjectRequired;
    public const string FutureDate = PersonService.FutureDate;
    public const string TooLong = "errors.hrm.ssp.too_long";
    private const int Length = 200;

    /// <summary>The field errors of a proposal (empty when it can be applied) and the current values it replaces.</summary>
    public async Task<(Dictionary<string, string[]> Errors, object? Before)> CheckAsync(Guid personId, string kind, Guid? entityId, JsonElement proposed, DateOnly today, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (proposed.ValueKind != JsonValueKind.Object)
        {
            errors["proposed"] = [ObjectRequired];
            return (errors, null);
        }

        switch (kind)
        {
            case ChangeKinds.Contact:
                {
                    var existing = entityId is { } id ? await db.Set<PersonContact>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.PersonId == personId, ct).ConfigureAwait(false) : null;
                    if (entityId is not null && existing is null)
                    {
                        errors["entityId"] = [SelfServiceErrors.RowGone];
                    }

                    var kindCode = Text(proposed, "kind") ?? existing?.Kind;
                    if (kindCode is null || !PersonService.SelfContactKinds.Contains(kindCode, StringComparer.Ordinal) || existing?.Kind is "phone_work" or "email_work")
                    {
                        errors["kind"] = [kindCode is null ? Required : UnknownCode];
                    }

                    CheckText(errors, "value", Text(proposed, "value") ?? existing?.Value, required: true);
                    return (errors, existing is null ? null : new { kind = existing.Kind, value = existing.Value, isPrimary = existing.IsPrimary });
                }

            case ChangeKinds.EmergencyContact:
            case ChangeKinds.Dependent:
                {
                    var existing = entityId is { } id ? await db.Set<PersonRelation>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.PersonId == personId && !r.IsDeleted, ct).ConfigureAwait(false) : null;
                    if (entityId is not null && (existing is null || (kind == ChangeKinds.EmergencyContact ? !existing.IsEmergencyContact : !existing.IsDependent)))
                    {
                        errors["entityId"] = [SelfServiceErrors.RowGone];
                    }

                    var relation = Text(proposed, "relation") ?? existing?.Relation;
                    if (relation is null || !PeopleCatalogue.Default.Relations.Any(r => r.Code == relation))
                    {
                        errors["relation"] = [relation is null ? Required : UnknownCode];
                    }

                    CheckText(errors, "fullName", Text(proposed, "fullName") ?? existing?.FullName, required: true);
                    CheckText(errors, "phone", Text(proposed, "phone"), required: false);
                    if (DateOf(proposed, "dateOfBirth") is { } birth && birth > today)
                    {
                        errors["dateOfBirth"] = [FutureDate];
                    }

                    if (Text(proposed, "gender") is { } gender && !new[] { "male", "female", "other", "unspecified" }.Contains(gender, StringComparer.Ordinal))
                    {
                        errors["gender"] = [UnknownCode];
                    }

                    return (errors, existing is null ? null : new { relation = existing.Relation, fullName = existing.FullName, phone = existing.Phone });
                }

            case ChangeKinds.Address:
                {
                    var kindCode = Text(proposed, "kind");
                    if (kindCode is null || !PersonService.AddressKinds.Contains(kindCode, StringComparer.Ordinal))
                    {
                        errors["kind"] = [kindCode is null ? Required : UnknownCode];
                    }

                    if (!proposed.TryGetProperty("address", out var address) || address.ValueKind != JsonValueKind.Object || !address.EnumerateObject().Any())
                    {
                        errors["address"] = [ObjectRequired];
                    }

                    object? before = null;
                    if (kindCode is not null && errors.Count == 0)
                    {
                        var current = await db.Set<PersonAddress>().AsNoTracking()
                            .Where(a => a.PersonId == personId && a.Kind == kindCode && a.ValidFrom <= today && (a.ValidTo == null || a.ValidTo > today))
                            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
                        before = current is null ? null : new { kind = current.Kind, address = current.Address.RootElement.Clone(), validFrom = current.ValidFrom };
                    }

                    return (errors, before);
                }

            case ChangeKinds.MaritalStatus:
                {
                    var code = Text(proposed, "maritalStatus");
                    if (code is null || !PeopleCatalogue.Default.MaritalStatuses.Any(m => m.Code == code))
                    {
                        errors["maritalStatus"] = [code is null ? Required : UnknownCode];
                    }

                    var person = await db.Set<Person>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == personId, ct).ConfigureAwait(false);
                    return (errors, new { maritalStatus = person?.MaritalStatus });
                }

            case ChangeKinds.Photo:
                {
                    var person = await db.Set<Person>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == personId, ct).ConfigureAwait(false);
                    if (!proposed.TryGetProperty("fileId", out var file) || file.ValueKind != JsonValueKind.String || !Guid.TryParse(file.GetString(), out _))
                    {
                        errors["fileId"] = [Required];
                    }

                    return (errors, new { photoFileId = person?.PhotoFileId });
                }

            default:
                errors["kind"] = [SelfServiceErrors.KindUnknown];
                return (errors, null);
        }
    }

    /// <summary>Applies a checked proposal as of <paramref name="today"/> in the caller's context (not saved). A conflict with the person's present data is answered as an error key.</summary>
    public async Task<string?> ApplyAsync(Guid personId, string kind, Guid? entityId, JsonElement proposed, DateOnly today, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        switch (kind)
        {
            case ChangeKinds.Contact:
                {
                    var row = entityId is { } id ? await db.Set<PersonContact>().FirstOrDefaultAsync(c => c.Id == id && c.PersonId == personId, ct).ConfigureAwait(false) : null;
                    if (entityId is not null && row is null)
                    {
                        return SelfServiceErrors.RowGone;
                    }

                    // R-1662: a request waiting since before the upgrade may name a work contact; approving it must not write one.
                    if (!PersonService.SelfContactKinds.Contains(Text(proposed, "kind") ?? row?.Kind, StringComparer.Ordinal) || row?.Kind is "phone_work" or "email_work")
                    {
                        return UnknownCode;
                    }

                    var adding = row is null;
                    row ??= new PersonContact { Id = Guid.CreateVersion7(now), PersonId = personId, Kind = string.Empty, Value = string.Empty, CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor, RowVersion = 1 };
                    row.Kind = Text(proposed, "kind") ?? row.Kind;
                    row.Value = Text(proposed, "value") ?? row.Value;
                    if (Bool(proposed, "isPrimary") is { } primary)
                    {
                        row.IsPrimary = primary;
                    }

                    if (row.IsPrimary)
                    {
                        foreach (var other in await db.Set<PersonContact>().Where(c => c.PersonId == personId && c.Kind == row.Kind && c.IsPrimary && c.Id != row.Id).ToListAsync(ct).ConfigureAwait(false))
                        {
                            other.IsPrimary = false;
                            EmploymentApplier.Bump(other, now, actor);
                        }
                    }

                    if (adding)
                    {
                        db.Add(row);
                    }
                    else
                    {
                        EmploymentApplier.Bump(row, now, actor);
                    }

                    return null;
                }

            case ChangeKinds.EmergencyContact:
            case ChangeKinds.Dependent:
                {
                    var row = entityId is { } id ? await db.Set<PersonRelation>().FirstOrDefaultAsync(r => r.Id == id && r.PersonId == personId && !r.IsDeleted, ct).ConfigureAwait(false) : null;
                    if (entityId is not null && row is null)
                    {
                        return SelfServiceErrors.RowGone;
                    }

                    var adding = row is null;
                    row ??= new PersonRelation { Id = Guid.CreateVersion7(now), PersonId = personId, Relation = string.Empty, FullName = string.Empty, CreatedAt = now, CreatedBy = actor, UpdatedAt = now, UpdatedBy = actor, RowVersion = 1 };
                    row.Relation = Text(proposed, "relation") ?? row.Relation;
                    row.FullName = Text(proposed, "fullName") ?? row.FullName;
                    row.Phone = proposed.TryGetProperty("phone", out _) ? Text(proposed, "phone") : row.Phone;
                    row.DateOfBirth = DateOf(proposed, "dateOfBirth") ?? row.DateOfBirth;
                    row.Gender = Text(proposed, "gender") ?? row.Gender;
                    if (kind == ChangeKinds.EmergencyContact)
                    {
                        row.IsEmergencyContact = true;
                    }
                    else
                    {
                        row.IsDependent = true;
                    }

                    if (adding)
                    {
                        db.Add(row);
                    }
                    else
                    {
                        EmploymentApplier.Bump(row, now, actor);
                    }

                    return null;
                }

            case ChangeKinds.Address:
                {
                    var kindCode = Text(proposed, "kind")!;
                    var from = DateOf(proposed, "validFrom") ?? today;
                    var history = await db.Set<PersonAddress>().Where(a => a.PersonId == personId && a.Kind == kindCode).ToListAsync(ct).ConfigureAwait(false);
                    if (history.Any(a => a.ValidFrom == from))
                    {
                        return SelfServiceErrors.AddressSameStart;
                    }

                    var covering = history.FirstOrDefault(a => a.ValidFrom < from && (a.ValidTo is null || a.ValidTo > from));
                    var next = history.Where(a => a.ValidFrom > from).OrderBy(a => a.ValidFrom).FirstOrDefault();
                    var row = new PersonAddress
                    {
                        Id = Guid.CreateVersion7(now),
                        PersonId = personId,
                        Kind = kindCode,
                        Address = JsonDocument.Parse(proposed.GetProperty("address").GetRawText()),
                        ValidFrom = from,
                        ValidTo = covering?.ValidTo is { } end && (next is null || end < next.ValidFrom) ? end : next?.ValidFrom,
                        CreatedAt = now,
                        CreatedBy = actor,
                        UpdatedAt = now,
                        UpdatedBy = actor,
                        RowVersion = 1,
                    };
                    if (covering is not null)
                    {
                        covering.ValidTo = from;
                        EmploymentApplier.Bump(covering, now, actor);
                    }

                    db.Add(row);
                    return null;
                }

            case ChangeKinds.MaritalStatus:
                {
                    var person = await db.Set<Person>().FirstOrDefaultAsync(p => p.Id == personId && !p.IsDeleted, ct).ConfigureAwait(false);
                    if (person is null)
                    {
                        return SelfServiceErrors.RowGone;
                    }

                    person.MaritalStatus = Text(proposed, "maritalStatus");
                    EmploymentApplier.Bump(person, now, actor);
                    return null;
                }

            case ChangeKinds.Photo:
                {
                    var person = await db.Set<Person>().FirstOrDefaultAsync(p => p.Id == personId && !p.IsDeleted, ct).ConfigureAwait(false);
                    if (person is null)
                    {
                        return SelfServiceErrors.RowGone;
                    }

                    person.PhotoFileId = Guid.Parse(proposed.GetProperty("fileId").GetString()!);
                    EmploymentApplier.Bump(person, now, actor);
                    return null;
                }

            default:
                return SelfServiceErrors.KindUnknown;
        }
    }

    private static void CheckText(Dictionary<string, string[]> errors, string field, string? value, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
            {
                errors[field] = [Required];
            }
        }
        else if (value.Trim().Length > Length)
        {
            errors[field] = [TooLong];
        }
    }

    private static string? Text(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { } s && s.Trim().Length > 0 ? s.Trim() : null;

    private static bool? Bool(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static DateOnly? DateOf(JsonElement o, string name) =>
        Text(o, name) is { } s && DateOnly.TryParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : null;
}
