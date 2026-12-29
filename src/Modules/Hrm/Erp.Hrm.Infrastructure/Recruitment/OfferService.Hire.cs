using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.People;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

// Conversion of an accepted offer into an employee (slice S1.66 Build item 18; FR-HRM-REC-11): the recruiter confirms a prefilled hire form; the person and employment come from the
// existing hire service (nothing here inserts into hrm.persons, hrm.employments or hrm.compensation_assignments); the company, joining date and title are the offer's and the
// requisition's whatever the form says; the offer's lines go to the compensation service, which reads them from the approved offer itself: whoever hires without rights over salaries sends
// payroll a request (G15, R-3466, R-3528). An own employee is moved, never hired a second time (R-3531). The consumer of
// hrm.employee_hired launches the onboarding checklist; the position is filled by the assignment the hire writes (the strength guard counts it).
internal sealed partial class OfferService
{
    public const string CompensationPending = "errors.hrm.offer.compensation_pending";
    public const string RequisitionNotOpen = "errors.hrm.offer.requisition_not_open";
    public const string RequisitionFull = "errors.hrm.offer.requisition_full";
    public const string NotAccepted = "errors.hrm.offer.not_accepted";
    public const string NotCountersigned = "errors.hrm.offer.not_countersigned";
    public const string AlreadyHired = "errors.hrm.offer.already_hired";
    public const string HireFormRequired = "errors.hrm.offer.hire_form_required";
    public const string StructureRequired = "errors.hrm.offer.structure_required";
    public const string NoPayLines = "errors.hrm.offer.no_pay_lines";
    public const string HireUnitDiffers = "errors.hrm.offer.hire_unit_differs";
    public const string HireGradeDiffers = "errors.hrm.offer.hire_grade_differs";
    public const string PayReasonKey = "hrm.offer.hire_pay_reason";
    public const string InternalCandidate = "errors.hrm.offer.internal_candidate";
    public const string InternalOtherCompany = "errors.hrm.offer.internal_other_company";
    public const string NotInternal = "errors.hrm.offer.not_internal";

    /// <summary>The reason of the first pay of a new employee (a reason of the event kind <c>salary_revision</c>).</summary>
    public const string FirstPay = "initial_pay";

    private static readonly string[] MoveKinds = ["transfer", "promotion"];
    private static readonly string[] CurrentEmployment = ["pre_joining", "active", "on_notice"];

    public async Task<PeopleResult> HirePrefillAsync(Guid id, CancellationToken cancellationToken)
    {
        // The prefill shows the candidate's contact values, so it also needs the right to read candidates (their field security is the candidate service's).
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersHire, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var offer = await db.Set<Offer>().AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, cancellationToken).ConfigureAwait(false);
        var application = offer is null ? null : await ApplicationOfAsync(offer, RecruitmentPermissions.OffersHire, cancellationToken).ConfigureAwait(false);
        if (offer is null || application is null || !await scope.HoldsForAsync(application, RecruitmentPermissions.CandidatesRead, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var candidate = await db.Set<Candidate>().AsNoTracking().FirstAsync(c => c.Id == offer.CandidateId, cancellationToken).ConfigureAwait(false);
        var requisition = await db.Set<Requisition>().AsNoTracking().FirstAsync(r => r.Id == application.RequisitionId, cancellationToken).ConfigureAwait(false);
        // The values follow the candidate field plan of this application (review S1.66c M2, R-1317): a field the caller's role hides is absent, a masked one is not offered as a contact.
        var maps = await CandidateFieldReads.MapsAsync(db, fields, scope, [candidate.Id], cancellationToken).ConfigureAwait(false);
        var values = CandidateFieldReads.Shape(new JsonObject
        {
            ["id"] = candidate.Id, ["firstName"] = candidate.FirstName, ["lastName"] = candidate.LastName, ["email"] = candidate.Email, ["phone"] = candidate.Phone, ["city"] = candidate.City, ["nationalIdLast4"] = candidate.NationalIdLast4,
            ["profile"] = candidate.Profile is null ? null : JsonNode.Parse(candidate.Profile.RootElement.GetRawText()),
        }, maps, candidate.Id);
        var map = maps.GetValueOrDefault(candidate.Id);
        if (map is not null)
        {
            var shown = CandidateFieldReads.Shown([values], [map]);
            if (shown.Count > 0)
            {
                await accessLog.RecordAsync("hrm.candidates", candidate.Id, shown, "view", 1, cancellationToken).ConfigureAwait(false); // the contacts are logged every time (review S1.66c M2)
            }
        }

        bool Clear(string key) => map is not null && map.Of(key) >= FieldAccessLevel.ReadOnly;
        var contacts = new List<object>();
        if (Clear("email") && values["email"]?.GetValue<string>() is { Length: > 0 } email)
        {
            contacts.Add(new { kind = "email", value = email });
        }

        if (Clear("phone") && values["phone"]?.GetValue<string>() is { Length: > 0 } phone)
        {
            contacts.Add(new { kind = "phone", value = phone });
        }

        var lines = await db.Set<OfferLine>().AsNoTracking().Where(l => l.OfferId == offer.Id).Select(l => new { l.ComponentCode, l.CurrencyCode }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var codes = lines.Select(l => l.ComponentCode).ToList();
        var structures = codes.Count == 0 ? [] : await compensation.StructureChoicesAsync(application.CompanyId, offer.StartDate, lines[0].CurrencyCode, codes, cancellationToken).ConfigureAwait(false);
        var employment = candidate.EmploymentId is { } linked ? await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == linked, cancellationToken).ConfigureAwait(false) : null;
        var profile = Clear("profile") && candidate.Profile is not null ? candidate.Profile.RootElement.Clone() : (JsonElement?)null;
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            offerId = offer.Id,
            candidateId = offer.CandidateId,
            rowVersion = offer.RowVersion,
            ready = offer.Status == OfferCodes.Accepted && offer.CountersignedAt is not null && offer.EmploymentId is null,
            hire = new
            {
                person = new { firstName = values["firstName"]?.GetValue<string>(), lastName = values["lastName"]?.GetValue<string>() },
                contacts,
                companyId = application.CompanyId,
                joiningDate = offer.StartDate,
                employeeType = requisition.EmploymentType,
                assignment = new
                {
                    orgUnitId = requisition.OrgUnitId, positionId = requisition.PositionId, gradeId = requisition.GradeId, locationId = requisition.LocationId, title = offer.JobTitle,
                    managerEmploymentId = requisition.HiringManagerEmploymentId,
                },
            },
            city = Clear("city") ? candidate.City : null,
            nationalId = Clear("national_id_last4") && candidate.NationalIdKind is not null ? new { kind = candidate.NationalIdKind, last4 = candidate.NationalIdLast4 } : null,
            profile,
            // The structures by name (R-3466): who hires chooses one, and learns which ones take the pay items of the offer; no component and no amount is answered.
            pay = codes.Count == 0 ? null : new { items = codes.Count, structures },
            own = employment is null ? null : new { employmentId = employment.Id, personId = employment.PersonId, employeeNo = employment.EmployeeNo, current = CurrentEmployment.Contains(employment.Status), sameCompany = employment.CompanyId == application.CompanyId },
        });
    }

    public async Task<PeopleResult> HireAsync(Guid id, OfferHire hire, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hire);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersHire, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (hire.Hire is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["hire"] = [HireFormRequired] });
        }

        Guid employmentId;
        string? moveStatus = null;
        Guid application;
        var offerLines = new List<OfferLine>();
        Offer offer;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var (locked, refused) = await LockedAsync(id, hire.RowVersion, RecruitmentPermissions.OffersHire, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            offer = locked!;
            if (await CandidateUserAsync(offer.CandidateId, cancellationToken).ConfigureAwait(false) == actor.UserId)
            {
                return PeopleResult.Forbidden(OwnCandidate);
            }

            if (offer.EmploymentId is not null)
            {
                return PeopleResult.Conflict(AlreadyHired);
            }

            if (offer.Status != OfferCodes.Accepted)
            {
                return PeopleResult.Conflict(NotAccepted);
            }

            if (offer.CountersignedAt is null)
            {
                return PeopleResult.Conflict(NotCountersigned);
            }

            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {offer.ApplicationId} for update", cancellationToken).ConfigureAwait(false);
            var app = await db.Set<JobApplication>().FirstAsync(a => a.Id == offer.ApplicationId, cancellationToken).ConfigureAwait(false);
            var requisition = await db.Set<Requisition>().FirstAsync(r => r.Id == app.RequisitionId, cancellationToken).ConfigureAwait(false);
            offerLines = await db.Set<OfferLine>().AsNoTracking().Where(l => l.OfferId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
            // The requisition is locked and looked at: a filled, cancelled or closed one takes no hire, and never beyond its headcount (review S1.66c M4).
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.requisitions where id = {requisition.Id} for update", cancellationToken).ConfigureAwait(false);
            await db.Entry(requisition).ReloadAsync(cancellationToken).ConfigureAwait(false);
            if (requisition.Status != RecruitmentCodes.Open)
            {
                return PeopleResult.Conflict(RequisitionNotOpen);
            }

            if (await db.Set<RequisitionHire>().CountAsync(h => h.RequisitionId == requisition.Id, cancellationToken).ConfigureAwait(false) >= requisition.Headcount)
            {
                return PeopleResult.Conflict(RequisitionFull);
            }

            if (await CurrencyRefusalAsync(app.CompanyId, offerLines.Select(l => l.CurrencyCode), cancellationToken).ConfigureAwait(false) is { } wrongCurrency)
            {
                return wrongCurrency;
            }

            if (hire.StructureId is null && offerLines.Count > 0)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["structureId"] = [StructureRequired] });
            }

            var codes = offerLines.Select(l => l.ComponentCode).ToList();
            if (await db.Set<PayComponent>().AsNoTracking().CountAsync(c => c.CompanyId == app.CompanyId && !c.IsDeleted && codes.Contains(c.Code), cancellationToken).ConfigureAwait(false) < codes.Count)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["lines"] = [ComponentUnknown] });
            }

            // The structure and the reason are judged before anybody is hired: a hire whose pay then fails would leave a person without a salary (G15, R-3528).
            if (offerLines.Count > 0)
            {
                var chosen = (await compensation.StructureChoicesAsync(app.CompanyId, offer.StartDate, offerLines[0].CurrencyCode, codes, cancellationToken).ConfigureAwait(false)).FirstOrDefault(c => c.Id == hire.StructureId);
                if (chosen is null || chosen.Problem is not null)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["structureId"] = [chosen?.Problem ?? Payroll.CompensationPlanner.StructureUnknown] });
                }

                if (!string.IsNullOrWhiteSpace(hire.ReasonCode) && !EmploymentCatalogue.Default.IsReason("salary_revision", hire.ReasonCode.Trim()))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["reasonCode"] = [Payroll.CompensationPlanner.ReasonUnknown] });
                }
            }

            var form = hire.Hire;
            // The approved requisition fixes the unit and, when it names one, the grade of the hire (review S1.66c L7, R-1318): a form that says otherwise is refused, not followed.
            if (form.Assignment?.OrgUnitId is { } formUnit && formUnit != requisition.OrgUnitId)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["assignment.orgUnitId"] = [HireUnitDiffers] });
            }

            if (requisition.GradeId is { } requiredGrade && form.Assignment?.GradeId is { } formGrade && formGrade != requiredGrade)
            {
                return PeopleResult.Fields(new Dictionary<string, string[]> { ["assignment.gradeId"] = [HireGradeDiffers] });
            }

            var assignment = new AssignmentInput
            {
                OrgUnitId = requisition.OrgUnitId,
                BranchId = form.Assignment?.BranchId,
                LocationId = form.Assignment?.LocationId ?? requisition.LocationId,
                PositionId = requisition.PositionId ?? form.Assignment?.PositionId,
                GradeId = requisition.GradeId ?? form.Assignment?.GradeId,
                Title = offer.JobTitle,
                PayGroupId = form.Assignment?.PayGroupId,
                // The hiring manager stands in only while the form says nothing: who took the name away on the form names it in "clear".
                ManagerEmploymentId = form.Assignment?.ManagerEmploymentId ?? (form.Assignment?.Clear?.Contains("managerEmploymentId", StringComparer.Ordinal) == true ? null : requisition.HiringManagerEmploymentId),
                CostAllocation = form.Assignment?.CostAllocation,
                Fte = form.Assignment?.Fte,
                WorkSchedule = form.Assignment?.WorkSchedule,
            };
            var linked = await db.Set<Candidate>().AsNoTracking().Where(c => c.Id == offer.CandidateId).Select(c => c.EmploymentId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var own = linked is null ? null : await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == linked && CurrentEmployment.Contains(e.Status), cancellationToken).ConfigureAwait(false);
            if (own is null && hire.Move is not null)
            {
                return PeopleResult.Conflict(NotInternal);
            }

            if (own is not null)
            {
                // FR-XM-28, R-3531: one person, one record. The offer changes the employment the person has; another company's needs the transfer between companies (FR-XM-30).
                if (own.CompanyId != app.CompanyId)
                {
                    return PeopleResult.Conflict(InternalOtherCompany);
                }

                if (hire.Move is not { } move)
                {
                    return PeopleResult.Conflict(InternalCandidate, new Dictionary<string, object?> { ["employmentId"] = own.Id });
                }

                if (!MoveKinds.Contains(move.Kind, StringComparer.Ordinal))
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["move.kind"] = [RecruitmentErrors.Invalid] });
                }

                var moved = await employments.RecordChangeAsync(own.Id, new EmploymentChangeRequest
                {
                    Kind = move.Kind, ReasonCode = move.ReasonCode, EffectiveDate = offer.StartDate, Notes = form.Notes, Assignment = assignment, RowVersion = own.RowVersion,
                }, cancellationToken).ConfigureAwait(false);
                if (moved.Outcome is not (PeopleOutcome.Created or PeopleOutcome.Done or PeopleOutcome.Pending))
                {
                    await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    db.ChangeTracker.Clear();
                    return moved;
                }

                employmentId = own.Id;
                moveStatus = JsonSerializer.SerializeToElement(moved.Body, RecruitmentSupport.Web) is { ValueKind: JsonValueKind.Object } saved && saved.TryGetProperty("status", out var status) ? status.GetString() : null;
            }
            else
            {
                var request = new HireRequest
                {
                    PersonId = form.PersonId,
                    Person = form.Person,
                    CompanyId = app.CompanyId,
                    EmployeeType = form.EmployeeType ?? requisition.EmploymentType,
                    JoiningDate = offer.StartDate,
                    ServiceStartDate = form.ServiceStartDate,
                    ExpectedEndDate = form.ExpectedEndDate,
                    EmployeeNo = form.EmployeeNo,
                    ReasonCode = form.ReasonCode,
                    Notes = form.Notes,
                    Custom = form.Custom,
                    Assignment = assignment,
                };
                var hired = await employments.HireAsync(request, cancellationToken).ConfigureAwait(false);
                if (hired.Outcome != PeopleOutcome.Created)
                {
                    await tx.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    db.ChangeTracker.Clear();
                    return hired;
                }

                var created = JsonSerializer.SerializeToElement(hired.Body, RecruitmentSupport.Web);
                // A hire of an existing person answers the employment itself; a hire of a new person answers {person, employment}.
                employmentId = (created.TryGetProperty("employment", out var nested) ? nested : created).GetProperty("id").GetGuid();
            }

            var now = clock.UtcNow;
            db.Add(new RequisitionHire
            {
                Id = Guid.CreateVersion7(now),
                RequisitionId = requisition.Id,
                ApplicationId = app.Id,
                OfferId = offer.Id,
                EmploymentId = employmentId,
                FilledAt = now,
                IsMove = own is not null,
                CreatedAt = now,
                CreatedBy = actor.UserId,
            });
            offer.EmploymentId = employmentId;
            offer.HiredAt = now;
            offer.HiredBy = actor.UserId;
            EmploymentApplier.Bump(offer, now, actor.UserId);
            app.Status = OfferCodes.Hired;
            EmploymentApplier.Bump(app, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            var hires = await db.Set<RequisitionHire>().CountAsync(h => h.RequisitionId == requisition.Id, cancellationToken).ConfigureAwait(false);
            if (requisition.Status == RecruitmentCodes.Open && hires >= requisition.Headcount)
            {
                requisition.Status = RecruitmentCodes.Filled;
                EmploymentApplier.Bump(requisition, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            application = app.Id;
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(PersonServiceKeys.Concurrency);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg)
        {
            db.ChangeTracker.Clear();
            return Refusal(pg) ?? PersonService.Refusal(pg);
        }

        var pay = offerLines.Count == 0 ? null : await compensation.RequestForOfferAsync(id, hire.StructureId, hire.ReasonCode, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Created, Body: new
        {
            offerId = id,
            applicationId = application,
            employmentId,
            move = moveStatus,
            compensation = pay is null ? "none" : pay.Outcome is PeopleOutcome.Pending ? "waiting_for_approval" : pay.Outcome is PeopleOutcome.Created or PeopleOutcome.Done ? "assigned" : "failed",
            compensationError = pay is { Outcome: not (PeopleOutcome.Pending or PeopleOutcome.Created or PeopleOutcome.Done) } ? pay.Error : null,
            compensationFields = pay is { Outcome: not (PeopleOutcome.Pending or PeopleOutcome.Created or PeopleOutcome.Done) } ? pay.FieldErrors : null,
        });
    }

    /// <summary>Tries the compensation step of a hire again after it failed (the hire itself stands).</summary>
    public async Task<PeopleResult> CompensationAsync(Guid id, OfferHire hire, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hire);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersHire, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var offer = await db.Set<Offer>().AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, cancellationToken).ConfigureAwait(false);
        if (offer is null || await ApplicationOfAsync(offer, RecruitmentPermissions.OffersHire, cancellationToken).ConfigureAwait(false) is null)
        {
            return PeopleResult.NotFound;
        }

        if (await CandidateUserAsync(offer.CandidateId, cancellationToken).ConfigureAwait(false) == actor.UserId)
        {
            return PeopleResult.Forbidden(OwnCandidate);
        }

        if (offer.EmploymentId is not { } employment)
        {
            return PeopleResult.Conflict(NotAccepted);
        }

        if (await PayGivenAsync(offer, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(AlreadyHired);
        }

        if (!await db.Set<OfferLine>().AsNoTracking().AnyAsync(l => l.OfferId == id, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(NoPayLines);
        }

        // One request at a time: the offer row is locked for the step and a request still waiting for its second person stops a second one (review S1.66c M5).
        PeopleResult? outcome = null;
        await using (var tx = await HrmTransactions.BeginAsync(db, cancellationToken).ConfigureAwait(false))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.offers where id = {id} for update", cancellationToken).ConfigureAwait(false);
            if ((await held.PendingAsync(Payroll.PayHeldChanges.CompensationKind, employment, cancellationToken).ConfigureAwait(false)).Count > 0)
            {
                outcome = PeopleResult.Conflict(CompensationPending);
            }
            else
            {
                outcome = await compensation.RequestForOfferAsync(id, hire.StructureId, hire.ReasonCode, cancellationToken).ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return outcome;
    }

    private async Task<string?> CurrencyOfAsync(Guid companyId, CancellationToken ct) =>
        (await db.Database.SqlQuery<string>($"select base_currency_code::text as \"Value\" from org.companies where id = {companyId}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault()?.Trim();

    /// <summary>Refuses (409) lines in any currency but the company's: the threshold, the approval and the pay step all read amounts in the company's currency (review S1.66c M3).</summary>
    private async Task<PeopleResult?> CurrencyRefusalAsync(Guid companyId, IEnumerable<string> currencies, CancellationToken ct)
    {
        var baseCode = await CurrencyOfAsync(companyId, ct).ConfigureAwait(false);
        return baseCode is null || currencies.Any(c => !string.Equals(c, baseCode, StringComparison.Ordinal))
            ? PeopleResult.Fields(new Dictionary<string, string[]> { ["lines"] = [CurrencyNotCompany] })
            : null;
    }

    /// <summary>Whether the employment the offer filled has a salary from the offer's first day on: for a move the salary the person had before does not count (R-3531).</summary>
    private Task<bool> PayGivenAsync(Offer offer, CancellationToken ct) =>
        db.Set<CompensationAssignment>().AsNoTracking().AnyAsync(c => c.EmploymentId == offer.EmploymentId && c.ValidFrom >= offer.StartDate, ct);
}
