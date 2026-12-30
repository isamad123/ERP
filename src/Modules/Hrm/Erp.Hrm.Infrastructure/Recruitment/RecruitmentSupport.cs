using System.Text.Json;
using Erp.Hrm.Application.People;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>Error keys and small helpers shared by the recruitment services (slice S1.66a).</summary>
internal static class RecruitmentErrors
{
    public const string NotDraft = "errors.hrm.recruitment.not_draft";
    public const string BadStatus = "errors.hrm.recruitment.bad_status";
    public const string NotInCompany = "errors.hrm.recruitment.not_in_company";
    public const string PositionNotOpen = "errors.hrm.requisition.position_not_open";
    public const string PositionUnitDiffers = "errors.hrm.requisition.position_unit_differs";
    public const string NoVacancy = "errors.hrm.requisition.no_vacancy";
    public const string NoBudget = "errors.hrm.requisition.no_budget";
    public const string ExceptionNotNeeded = "errors.hrm.requisition.exception_not_needed";
    public const string NotEmployed = "errors.hrm.requisition.manager_not_employed";
    public const string UnknownUser = "errors.hrm.requisition.unknown_user";
    public const string RequisitionNotApproved = "errors.hrm.posting.requisition_not_approved";
    public const string HasApplications = "errors.hrm.posting.has_applications";
    public const string ClosesBeforeOpens = "errors.hrm.posting.closes_before_opens";
    public const string QuestionInvalid = "errors.hrm.posting.question_invalid";
    public const string TooManyQuestions = "errors.hrm.posting.too_many_questions";
    public const string AudienceFixed = "errors.hrm.posting.audience_fixed";
    public const string PublicInPast = "errors.hrm.posting.public_in_past";
    public const string PublicAfterClosing = "errors.hrm.posting.public_after_closing";
    public const string NotPublished = "errors.hrm.posting.not_published";
    public const string NotInReview = "errors.hrm.application.not_in_review";
    public const string NotActive = "errors.hrm.application.not_active";
    public const string OwnPosting = "errors.hrm.recruitment.own_posting";
    public const string Required = PersonService.Required;
    public const string TooLong = PersonService.TooLong;
    public const string Invalid = "errors.hrm.recruitment.invalid_value";
}

internal static class RecruitmentSupport
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, Web);

    public static JsonDocument Doc(object value) => JsonSerializer.SerializeToDocument(value, Web);

    /// <summary>The time zone of each company named, asked once per company (R-3532).</summary>
    public static async Task<Dictionary<Guid, TimeZoneInfo>> ZonesAsync(EmploymentApplier applier, IEnumerable<Guid> companies, CancellationToken ct)
    {
        var zones = new Dictionary<Guid, TimeZoneInfo>();
        foreach (var company in companies.Distinct())
        {
            zones[company] = await applier.ZoneAsync(company, ct).ConfigureAwait(false);
        }

        return zones;
    }

    public static (int Page, int Size) Paging(int page, int size) => (Math.Max(1, page), Math.Clamp(size, 1, 200));

    /// <summary>Runs <paramref name="work"/> in one transaction; a refusal rolls back. Concurrency and database refusals are answered as the person services answer them.</summary>
    public static async Task<PeopleResult> InTransactionAsync(HrmDbContext db, Func<Task<PeopleResult>> work, Func<PostgresException, PeopleResult?>? refusal, CancellationToken ct)
    {
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var result = await work().ConfigureAwait(false);
            if (result.Outcome is PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending or PeopleOutcome.NoContent)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                db.ChangeTracker.Clear();
            }

            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonService.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return refusal?.Invoke(pg) ?? PersonService.Refusal(pg);
        }
        catch (PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return refusal?.Invoke(pg) ?? PersonService.Refusal(pg);
        }
    }
}
