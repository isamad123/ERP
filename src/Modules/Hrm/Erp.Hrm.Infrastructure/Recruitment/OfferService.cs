using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Leave;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Metadata;
using Erp.Kernel.Contracts.Notifications;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Offers (slice S1.66 Build items 16 and 17; FR-HRM-REC-10; FR-XM-05, FR-XM-32). An offer is a draft of an application with lines (a pay component code and a typed amount; no tax,
/// no contribution, no salary-structure lookup), sent to document type <c>hrm.offer</c> (the recruiter's line manager, HR, and the finance approver at or above the setting
/// <c>hrm.rec.offer_finance_threshold</c> or when none is set; the creator, hiring manager and recruiter never decide), sent to the candidate on a single-use link when approved, and
/// accepted or declined by the candidate (<see cref="OfferPublicService"/>). A change after sending is a new version: the earlier one is kept and marked superseded, its link ends.
/// The document the candidate accepts is the offer's terms text and lines; its SHA-256 is recorded with the acceptance (R-1172: no PDF until the signing slice S1.74). Amounts are the
/// salary class: only holders of <c>hrm.offers.read_amounts</c> see them, every such read is logged.
/// </summary>
internal sealed partial class OfferService(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IWorkflowService workflow,
    IOptionListReader options,
    IDirectEmails emails,
    IEmploymentService employments,
    ICompensationService compensation,
    IHeldChanges held,
    ISensitiveAccessLog accessLog,
    IFieldAccess fields,
    CareersKeys keys,
    EmploymentApplier applier) : IOfferService
{
    public const string CurrencyNotCompany = "errors.hrm.offer.currency_not_company";
    public const string LiveExists = "errors.hrm.offer.live_exists";
    public const string NotOpen = "errors.hrm.offer.application_not_open";
    public const string BadStatus = "errors.hrm.offer.bad_status";
    public const string NotDraft = "errors.hrm.offer.not_draft";
    public const string Expired = "errors.hrm.offer.expired";
    public const string TemplateUnknown = "errors.hrm.offer.template_unknown";
    public const string TermsMissing = "errors.hrm.offer.terms_missing";
    public const string DefaultTemplate = "standard";
    public const string ComponentUnknown = "errors.hrm.offer.component_unknown";
    public const string TooLate = "errors.hrm.offer.expiry_in_past";
    public const string CandidateGone = "errors.hrm.offer.candidate_erased";
    public const string TokenPurpose = "hrm.offers.token_hash";

    private DbContextScopeSource Source => new(db);

    public async Task<PeopleResult> ListAsync(OfferQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var offers = db.Set<Offer>().AsNoTracking();
        if (query.ApplicationId is { } application)
        {
            offers = offers.Where(o => o.ApplicationId == application);
        }

        if (!string.IsNullOrEmpty(query.Status))
        {
            offers = offers.Where(o => o.Status == query.Status);
        }

        var applications = await scope.ApplyActionAsync(db.Set<JobApplication>().AsNoTracking(), ApplicationAccess.Scope, RecruitmentPermissions.OffersRead, Source, cancellationToken).ConfigureAwait(false);
        // Offers of a posting the caller applied for are left out, and refused when one application is asked for (R-3959).
        var own = await OwnApplications.PostingsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        if (own.Count > 0)
        {
            if (query.ApplicationId is { } chosen && await applications.AnyAsync(a => a.Id == chosen && own.Contains(a.PostingId), cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(RecruitmentErrors.OwnPosting);
            }

            applications = applications.Where(a => !own.Contains(a.PostingId));
        }

        var visible = from o in offers join a in applications on o.ApplicationId equals a.Id select o;
        var (page, size) = RecruitmentSupport.Paging(query.Page, query.PageSize);
        var total = await visible.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await visible.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        // The names follow the candidate field plan of the applications the caller reaches (review S1.66c M2, R-1317): a role that masks candidate names sees them masked here too.
        var names = await ShapedNamesAsync(rows.Select(r => r.CandidateId), cancellationToken).ConfigureAwait(false);

        var applicationIds = rows.Select(r => r.ApplicationId).ToList();
        var companies = await db.Set<JobApplication>().AsNoTracking().Where(a => applicationIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.CompanyId, cancellationToken).ConfigureAwait(false);
        var zones = await RecruitmentSupport.ZonesAsync(applier, companies.Values, cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            total, page, pageSize = size,
            items = rows.Select(o => new
            {
                id = o.Id, applicationId = o.ApplicationId, candidateId = o.CandidateId, candidateName = names.GetValueOrDefault(o.CandidateId), version = o.Version, status = o.Status, jobTitle = o.JobTitle,
                startDate = o.StartDate, expiresAt = o.ExpiresAt, expiresOn = RecruitmentDays.Of(o.ExpiresAt, zones[companies[o.ApplicationId]]), sentAt = o.SentAt, respondedAt = o.RespondedAt, countersignedAt = o.CountersignedAt, hiredAt = o.HiredAt, rowVersion = o.RowVersion,
            }),
        });
    }

    public async Task<PeopleResult> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var offer = await db.Set<Offer>().AsNoTracking().FirstOrDefaultAsync(o => o.Id == id, cancellationToken).ConfigureAwait(false);
        if (offer is null || await ApplicationOfAsync(offer, RecruitmentPermissions.OffersRead, cancellationToken).ConfigureAwait(false) is not { } application)
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(offer, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PeopleResult> PayItemsAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var application = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
        if (application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.OffersManage, Source, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var items = await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == application.CompanyId && !c.IsDeleted && c.IsActive && c.Kind == "earning").OrderBy(c => c.PayslipOrder).ThenBy(c => c.Code)
            .Select(c => new { c.Code, c.NameI18n }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new PeopleResult(PeopleOutcome.Done, Body: new
        {
            currencyCode = await CurrencyOfAsync(application.CompanyId, cancellationToken).ConfigureAwait(false),
            items = items.Select(c => new { code = c.Code, name = c.NameI18n.RootElement }),
        });
    }

    public async Task<PeopleResult> CreateAsync(OfferWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (write.ApplicationId is not { } applicationId)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["applicationId"] = [RecruitmentErrors.Required] });
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", cancellationToken).ConfigureAwait(false);
            var application = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
            if (application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.OffersManage, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            if (application.Status != RecruitmentCodes.Active || (application.ReviewNeeded && application.ReviewedAt is null))
            {
                return PeopleResult.Conflict(NotOpen);
            }

            var candidate = await db.Set<Candidate>().AsNoTracking().FirstAsync(c => c.Id == application.CandidateId, cancellationToken).ConfigureAwait(false);
            if (candidate.AnonymisedAt is not null || candidate.MergedIntoId is not null)
            {
                return PeopleResult.Conflict(CandidateGone);
            }

            var last = await db.Set<Offer>().AsNoTracking().Where(o => o.ApplicationId == applicationId).OrderByDescending(o => o.Version).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (last is not null && OfferCodes.Live.Contains(last.Status))
            {
                return PeopleResult.Conflict(LiveExists);
            }

            var now = clock.UtcNow;
            var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == application.PostingId, cancellationToken).ConfigureAwait(false);
            var offer = new Offer
            {
                Id = Guid.CreateVersion7(now),
                ApplicationId = application.Id,
                CandidateId = application.CandidateId,
                Version = (last?.Version ?? 0) + 1,
                PreviousOfferId = last?.Id,
                Status = OfferCodes.Draft,
                JobTitle = string.Empty,
                Language = posting.Language,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            if (await ApplyAsync(offer, application, write, now, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                return problem;
            }

            db.Add(offer);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await ReplaceLinesAsync(offer.Id, write.Lines!, now, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: await BodyAsync(offer, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> UpdateAsync(Guid id, OfferWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (offer, refused) = await LockedAsync(id, write.RowVersion, RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (offer!.Status != OfferCodes.Draft)
            {
                return PeopleResult.Conflict(NotDraft);
            }

            var application = await db.Set<JobApplication>().AsNoTracking().FirstAsync(a => a.Id == offer.ApplicationId, cancellationToken).ConfigureAwait(false);
            var now = clock.UtcNow;
            if (await ApplyAsync(offer, application, write, now, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                return problem;
            }

            EmploymentApplier.Bump(offer, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await ReplaceLinesAsync(offer.Id, write.Lines!, now, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(offer, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> SubmitAsync(Guid id, OfferAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        try
        {
            return await RecruitmentSupport.InTransactionAsync(db, async () =>
            {
                var (offer, refused) = await LockedAsync(id, action.RowVersion, RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false);
                if (refused is not null)
                {
                    return refused;
                }

                if (offer!.Status != OfferCodes.Draft)
                {
                    return PeopleResult.Conflict(NotDraft);
                }

                var lines = await db.Set<OfferLine>().AsNoTracking().Where(l => l.OfferId == id).ToListAsync(cancellationToken).ConfigureAwait(false);
                if (lines.Count == 0)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["lines"] = ["errors.hrm.offer.lines_required"] });
                }

                var application = await db.Set<JobApplication>().AsNoTracking().FirstAsync(a => a.Id == offer.ApplicationId, cancellationToken).ConfigureAwait(false);
                var now = clock.UtcNow;
                if (offer.ExpiresAt <= now)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["expiresAt"] = [TooLate] });
                }

                if (await CurrencyRefusalAsync(application.CompanyId, lines.Select(l => l.CurrencyCode), cancellationToken).ConfigureAwait(false) is { } wrongCurrency)
                {
                    return wrongCurrency;
                }

                // The terms the approvers read are the terms the candidate gets: made now, from the template as it is now, and sent as they are (review S1.66c L6, R-1319).
                var candidateRow = await db.Set<Candidate>().AsNoTracking().FirstAsync(c => c.Id == offer.CandidateId, cancellationToken).ConfigureAwait(false);
                if (candidateRow.AnonymisedAt is not null || candidateRow.MergedIntoId is not null)
                {
                    return PeopleResult.Conflict(CandidateGone);
                }

                var terms = await RenderTermsAsync(offer, candidateRow, await applier.ZoneAsync(application.CompanyId, cancellationToken).ConfigureAwait(false), lines, cancellationToken).ConfigureAwait(false);
                if (terms is null)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["termsTemplateCode"] = [TermsMissing] });
                }

                offer.TermsText = terms;
                var threshold = Decimal(await settings.GetAsync(HrmSettingKeys.HrmRecOfferFinanceThreshold, new SettingContext(application.CompanyId, null), cancellationToken).ConfigureAwait(false));
                var finance = OfferRules.NeedsFinance(OfferRules.Total(lines.Select(l => l.Amount)), threshold);
                var resubmit = offer.WorkflowInstanceId is not null; // returned to the requester: the same request starts again
                offer.Status = OfferCodes.Pending;
                offer.SubmittedAt = now;
                offer.SubmittedBy = actor.UserId;
                EmploymentApplier.Bump(offer, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                var today = await applier.TodayAsync(application.CompanyId, now, cancellationToken).ConfigureAwait(false);
                var requisition = await db.Set<Requisition>().AsNoTracking().FirstAsync(r => r.Id == application.RequisitionId, cancellationToken).ConfigureAwait(false);
                var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["company"] = RecruitmentSupport.Json(application.CompanyId.ToString()),
                    ["job_title"] = RecruitmentSupport.Json(offer.JobTitle),
                    ["version"] = RecruitmentSupport.Json(offer.Version),
                    ["finance"] = RecruitmentSupport.Json(finance),
                };
                var subjects = new List<Guid> { offer.CreatedBy, actor.UserId };
                if (await CandidateUserAsync(offer.CandidateId, cancellationToken).ConfigureAwait(false) is { } candidateUser)
                {
                    subjects.Add(candidateUser); // FR-XM-32, review S1.66d H3: an internal candidate never decides their own offer
                }

                if (requisition.HiringManagerEmploymentId is { } hiring
                    && await db.Set<Employment>().AsNoTracking().Where(e => e.Id == hiring).Select(e => e.UserRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) is { } hiringUser)
                {
                    values["hiring_manager"] = RecruitmentSupport.Json(hiringUser.ToString());
                    subjects.Add(hiringUser);
                }

                if (application.RecruiterUserId is { } recruiter)
                {
                    values["recruiter"] = RecruitmentSupport.Json(recruiter.ToString());
                    subjects.Add(recruiter);
                    var recruiterEmployment = await db.Set<Employment>().AsNoTracking().Where(e => e.UserRef == recruiter).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                    if (recruiterEmployment is { } re && await LeaveWorkflowValues.LineManagerAsync(db, re, today, cancellationToken).ConfigureAwait(false) is { } line)
                    {
                        values["line_manager"] = RecruitmentSupport.Json(line.ToString());
                    }
                }

                var tx = db.Database.CurrentTransaction!.GetDbTransaction();
                var started = resubmit
                    ? await workflow.ResubmitAsync(RecruitmentNames.OfferDocumentType, offer.Id, values, tx, cancellationToken).ConfigureAwait(false)
                    : await workflow.StartAsync(new WorkflowStartRequest(RecruitmentNames.OfferDocumentType, offer.Id, application.CompanyId, [.. subjects.Distinct()], values), tx, cancellationToken).ConfigureAwait(false);
                offer.WorkflowInstanceId = started.InstanceId;
                EmploymentApplier.Bump(offer, now, actor.UserId);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return new PeopleResult(PeopleOutcome.Pending, Body: await BodyAsync(offer, cancellationToken).ConfigureAwait(false));
            }, Refusal, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkflowException ex)
        {
            db.ChangeTracker.Clear();
            return PeopleResult.Conflict(ex.ErrorKey, ex.Details.Count == 0 ? null : new Dictionary<string, object?> { ["details"] = ex.Details });
        }
    }

    public async Task<PeopleResult> SendAsync(Guid id, OfferAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (offer, refused) = await LockedAsync(id, action.RowVersion, RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (offer!.Status != OfferCodes.Approved)
            {
                return PeopleResult.Conflict(BadStatus);
            }

            var now = clock.UtcNow;
            if (offer.ExpiresAt <= now)
            {
                return PeopleResult.Conflict(Expired);
            }

            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {offer.ApplicationId} for update", cancellationToken).ConfigureAwait(false);
            var application = await db.Set<JobApplication>().FirstAsync(a => a.Id == offer.ApplicationId, cancellationToken).ConfigureAwait(false);
            var candidate = await db.Set<Candidate>().AsNoTracking().FirstAsync(c => c.Id == offer.CandidateId, cancellationToken).ConfigureAwait(false);
            if (application.Status != RecruitmentCodes.Active || candidate.AnonymisedAt is not null || candidate.MergedIntoId is not null)
            {
                return PeopleResult.Conflict(application.Status != RecruitmentCodes.Active ? NotOpen : CandidateGone);
            }

            var lines = await db.Set<OfferLine>().AsNoTracking().Where(l => l.OfferId == id).OrderBy(l => l.ComponentCode).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(offer.TermsText))
            {
                // An offer approved before the terms were made at submission: made now, once.
                offer.TermsText = await RenderTermsAsync(offer, candidate, await applier.ZoneAsync(application.CompanyId, cancellationToken).ConfigureAwait(false), lines, cancellationToken).ConfigureAwait(false);
                if (offer.TermsText is null)
                {
                    return PeopleResult.Fields(new Dictionary<string, string[]> { ["termsTemplateCode"] = [TermsMissing] });
                }
            }

            offer.WrongCodes = 0;
            offer.DocumentSha256 = OfferText.Sha256(OfferText.Canonical(offer, lines));
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            offer.TokenHash = await keys.HashAsync(token, TokenPurpose, cancellationToken).ConfigureAwait(false);
            offer.Status = OfferCodes.Sent;
            offer.SentAt = now;
            offer.SentBy = actor.UserId;
            EmploymentApplier.Bump(offer, now, actor.UserId);
            application.Status = OfferCodes.Offered;
            EmploymentApplier.Bump(application, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            await QueueLinkAsync(offer, application, candidate, token, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(offer, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a sent offer a new link (review S1.66c L2, R-1315): the old link, ended after too many wrong codes or lost, stops working, the count of wrong codes starts again and the candidate is
    /// e-mailed the new link. Only a sent offer that has not expired; nothing about the offer changes.
    /// </summary>
    public async Task<PeopleResult> ResendAsync(Guid id, OfferAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (offer, refused) = await LockedAsync(id, action.RowVersion, RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            var now = clock.UtcNow;
            if (offer!.Status != OfferCodes.Sent)
            {
                return PeopleResult.Conflict(BadStatus);
            }

            if (offer.ExpiresAt <= now)
            {
                return PeopleResult.Conflict(Expired);
            }

            var application = await db.Set<JobApplication>().FirstAsync(a => a.Id == offer.ApplicationId, cancellationToken).ConfigureAwait(false);
            var candidate = await db.Set<Candidate>().AsNoTracking().FirstAsync(c => c.Id == offer.CandidateId, cancellationToken).ConfigureAwait(false);
            if (candidate.AnonymisedAt is not null || candidate.MergedIntoId is not null)
            {
                return PeopleResult.Conflict(CandidateGone);
            }

            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            offer.TokenHash = await keys.HashAsync(token, TokenPurpose, cancellationToken).ConfigureAwait(false);
            offer.WrongCodes = 0;
            EmploymentApplier.Bump(offer, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await QueueLinkAsync(offer, application, candidate, token, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(offer, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    private async Task QueueLinkAsync(Offer offer, JobApplication application, Candidate candidate, string token, CancellationToken ct)
    {
        var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == application.PostingId, ct).ConfigureAwait(false);
        await emails.QueueAsync(new DirectEmail(candidate.Email, RecruitmentNames.OfferLinkEvent, application.CompanyId, offer.Language,
            new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["posting_title"] = RecruitmentSupport.Json(posting.Title),
                ["expires"] = RecruitmentSupport.Json(OfferText.Moment(offer.ExpiresAt, await applier.ZoneAsync(application.CompanyId, ct).ConfigureAwait(false))),
            },
            new Dictionary<string, string>(StringComparer.Ordinal) { ["link"] = "/careers/offer/" + token }), db.Database.CurrentTransaction!.GetDbTransaction(), ct).ConfigureAwait(false);
    }

    public async Task<PeopleResult> WithdrawAsync(Guid id, OfferAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = action.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > OfferRules.ReasonLength)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [string.IsNullOrEmpty(reason) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong] });
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (offer, refused) = await LockedAsync(id, action.RowVersion, RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (offer!.Status is not (OfferCodes.Approved or OfferCodes.Sent))
            {
                return PeopleResult.Conflict(BadStatus);
            }

            var now = clock.UtcNow;
            await EndAsync(offer, OfferCodes.Withdrawn, reason, now, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(offer, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> NewVersionAsync(Guid id, OfferAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (previous, refused) = await LockedAsync(id, action.RowVersion, RecruitmentPermissions.OffersManage, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (previous!.Status is not (OfferCodes.Approved or OfferCodes.Sent or OfferCodes.Declined or OfferCodes.Expired or OfferCodes.Rejected))
            {
                return PeopleResult.Conflict(BadStatus);
            }

            if (await db.Set<Offer>().AsNoTracking().AnyAsync(o => o.ApplicationId == previous.ApplicationId && o.Version > previous.Version, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Conflict(LiveExists);
            }

            var now = clock.UtcNow;
            var lines = await db.Set<OfferLine>().AsNoTracking().Where(l => l.OfferId == previous.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            await EndAsync(previous, OfferCodes.Superseded, string.IsNullOrWhiteSpace(action.Reason) ? "new_version" : action.Reason!.Trim(), now, cancellationToken).ConfigureAwait(false);
            var next = new Offer
            {
                Id = Guid.CreateVersion7(now),
                ApplicationId = previous.ApplicationId,
                CandidateId = previous.CandidateId,
                Version = previous.Version + 1,
                PreviousOfferId = previous.Id,
                Status = OfferCodes.Draft,
                JobTitle = previous.JobTitle,
                StartDate = previous.StartDate,
                ExpiresAt = previous.ExpiresAt > now ? previous.ExpiresAt : now.AddDays(7),
                TermsTemplateCode = previous.TermsTemplateCode,
                Language = previous.Language,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            };
            db.Add(next);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await ReplaceLinesAsync(next.Id, [.. lines.Select(l => new OfferLineWrite(l.ComponentCode, l.Amount, l.CurrencyCode, l.Note))], now, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Created, Body: await BodyAsync(next, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> CountersignAsync(Guid id, OfferAction action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.OffersCountersign, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var (offer, refused) = await LockedAsync(id, action.RowVersion, RecruitmentPermissions.OffersCountersign, cancellationToken).ConfigureAwait(false);
            if (refused is not null)
            {
                return refused;
            }

            if (offer!.Status != OfferCodes.Accepted || offer.CountersignedAt is not null)
            {
                return PeopleResult.Conflict(BadStatus);
            }

            // FR-XM-32: whoever made, approved or sent the offer, or is the application's recruiter, never countersigns it.
            var application = await db.Set<JobApplication>().AsNoTracking().FirstAsync(a => a.Id == offer.ApplicationId, cancellationToken).ConfigureAwait(false);
            var accounts = await Access.OwnRows.SignInsOfAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
            if (new[] { offer.CreatedBy, offer.SubmittedBy, offer.SentBy, offer.DecidedBy, application.RecruiterUserId }.OfType<Guid>().Any(accounts.Contains))
            {
                return PeopleResult.Forbidden("errors.hrm.offer.own_offer");
            }

            if (await IsCandidateAsync(offer.CandidateId, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.Forbidden(OwnCandidate);
            }

            var now = clock.UtcNow;
            offer.CountersignedBy = actor.UserId;
            offer.CountersignedAt = now;
            EmploymentApplier.Bump(offer, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: await BodyAsync(offer, cancellationToken).ConfigureAwait(false));
        }, Refusal, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Ends an offer (withdrawn, superseded) in the caller's transaction: its link stops working and its application is open again.</summary>
    internal async Task EndAsync(Offer offer, string status, string reason, DateTimeOffset now, CancellationToken ct)
    {
        var wasSent = offer.Status == OfferCodes.Sent;
        offer.Status = status;
        offer.EndReason = reason;
        offer.TokenHash = null;
        EmploymentApplier.Bump(offer, now, actor.UserId);
        if (wasSent || offer.Status == OfferCodes.Withdrawn)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {offer.ApplicationId} for update", ct).ConfigureAwait(false);
            var application = await db.Set<JobApplication>().FirstAsync(a => a.Id == offer.ApplicationId, ct).ConfigureAwait(false);
            if (application.Status == OfferCodes.Offered)
            {
                application.Status = RecruitmentCodes.Active;
                EmploymentApplier.Bump(application, now, actor.UserId);
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private async Task<(Offer? Row, PeopleResult? Refusal)> LockedAsync(Guid id, long? rowVersion, string permission, CancellationToken ct)
    {
        if (rowVersion is null)
        {
            return (null, PeopleResult.Invalid(PersonServiceKeys.RowVersionRequired));
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.offers where id = {id} for update", ct).ConfigureAwait(false);
        var row = await db.Set<Offer>().FirstOrDefaultAsync(o => o.Id == id, ct).ConfigureAwait(false);
        if (row is null || await ApplicationOfAsync(row, permission, ct).ConfigureAwait(false) is not { } application)
        {
            return (null, PeopleResult.NotFound);
        }

        // Every step of an offer (R-3959); the countersignature and the hire of one's own offer say so in their own words.
        if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, ct).ConfigureAwait(false) is { } applied)
        {
            return (null, permission is RecruitmentPermissions.OffersCountersign or RecruitmentPermissions.OffersHire && await IsCandidateAsync(row.CandidateId, ct).ConfigureAwait(false)
                ? PeopleResult.Forbidden(OwnCandidate) : applied);
        }

        return row.RowVersion != rowVersion ? (null, PeopleResult.Conflict(PersonServiceKeys.Concurrency)) : (row, null);
    }

    /// <summary>The offer's application when the caller holds the right for it, and works on it unless they only read; null otherwise (an offer is seen through its application).</summary>
    private async Task<JobApplication?> ApplicationOfAsync(Offer offer, string permission, CancellationToken ct)
    {
        var application = await db.Set<JobApplication>().AsNoTracking().FirstOrDefaultAsync(a => a.Id == offer.ApplicationId, ct).ConfigureAwait(false);
        return application is not null && (permission == RecruitmentPermissions.OffersRead
            ? await scope.AllowsActionAsync(application, ApplicationAccess.Scope, permission, Source, ct).ConfigureAwait(false)
            : await scope.WorksOnAsync(application, permission, Source, ct).ConfigureAwait(false)) ? application : null;
    }

    /// <summary>Checks and copies the written values onto a draft; null when they are fine.</summary>
    private async Task<PeopleResult?> ApplyAsync(Offer offer, JobApplication application, OfferWrite write, DateTimeOffset now, CancellationToken ct)
    {
        var errors = OfferRules.CheckLines(write.Lines);
        var title = write.JobTitle?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > 200 || title.Any(char.IsControl))
        {
            errors["jobTitle"] = [string.IsNullOrEmpty(title) ? RecruitmentErrors.Required : RecruitmentErrors.Invalid];
        }

        if (write.StartDate is null)
        {
            errors["startDate"] = [RecruitmentErrors.Required];
        }

        var ends = write.ExpiresAt ?? (write.ExpiresOn is { } last ? RecruitmentDays.End(last, await applier.ZoneAsync(application.CompanyId, ct).ConfigureAwait(false)) : null);
        if (ends is not { } expires)
        {
            errors["expiresAt"] = [RecruitmentErrors.Required];
        }
        else if (expires <= now)
        {
            errors["expiresAt"] = [TooLate];
        }

        var language = write.Language ?? offer.Language;
        if (language is not ("en" or "ur"))
        {
            errors["language"] = [RecruitmentErrors.Invalid];
        }

        var template = await TemplateAsync(string.IsNullOrEmpty(write.TermsTemplateCode) ? DefaultTemplate : write.TermsTemplateCode, ct).ConfigureAwait(false);
        if (template is null)
        {
            errors["termsTemplateCode"] = [TemplateUnknown];
        }
        else if (language is "en" or "ur" && string.IsNullOrWhiteSpace(template.Terms(language)))
        {
            errors["termsTemplateCode"] = [TermsMissing]; // told while the offer is written, not when it is sent for approval (G15)
        }

        if (write.Lines is { Count: > 0 } && !errors.Keys.Any(k => k.StartsWith("lines", StringComparison.Ordinal)))
        {
            var codes = write.Lines.Select(l => l.ComponentCode!).ToList();
            var known = await db.Set<PayComponent>().AsNoTracking().Where(c => c.CompanyId == application.CompanyId && !c.IsDeleted && c.IsActive && codes.Contains(c.Code)).Select(c => c.Code).ToListAsync(ct).ConfigureAwait(false);
            for (var i = 0; i < codes.Count; i++)
            {
                if (!known.Contains(codes[i], StringComparer.Ordinal))
                {
                    errors["lines[" + i.ToString(CultureInfo.InvariantCulture) + "].componentCode"] = [ComponentUnknown];
                }
            }
        }

        if (errors.Count > 0)
        {
            return PeopleResult.Fields(errors);
        }

        offer.JobTitle = title!;
        offer.StartDate = write.StartDate!.Value;
        offer.ExpiresAt = ends!.Value;
        offer.Language = language;
        offer.TermsTemplateCode = string.IsNullOrEmpty(write.TermsTemplateCode) ? null : write.TermsTemplateCode;
        return null;
    }

    private async Task ReplaceLinesAsync(Guid offerId, IReadOnlyList<OfferLineWrite> lines, DateTimeOffset now, CancellationToken ct)
    {
        await db.Set<OfferLine>().Where(l => l.OfferId == offerId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        foreach (var l in lines)
        {
            db.Add(new OfferLine
            {
                Id = Guid.CreateVersion7(now),
                OfferId = offerId,
                ComponentCode = l.ComponentCode!,
                Amount = l.Amount!.Value,
                CurrencyCode = l.CurrencyCode!,
                Note = string.IsNullOrWhiteSpace(l.Note) ? null : l.Note.Trim(),
                CreatedAt = now,
                CreatedBy = actor.UserId,
                UpdatedAt = now,
                UpdatedBy = actor.UserId,
                RowVersion = 1,
            });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The terms text of the offer in its language from its template (the shipped <c>standard</c> one when none is named); null when the list has no text for that language.</summary>
    private async Task<string?> RenderTermsAsync(Offer offer, Candidate candidate, TimeZoneInfo zone, IReadOnlyList<OfferLine> lines, CancellationToken ct)
    {
        var template = await TemplateAsync(offer.TermsTemplateCode ?? DefaultTemplate, ct).ConfigureAwait(false);
        var names = await ComponentNamesAsync(offer.ApplicationId, lines, ct).ConfigureAwait(false);
        return template?.Terms(offer.Language) is { Length: > 0 } text
            ? OfferText.Terms(text, candidate.FirstName + " " + candidate.LastName, offer.JobTitle, offer.StartDate, OfferText.Moment(offer.ExpiresAt, zone), [.. lines.OrderBy(l => l.ComponentCode, StringComparer.Ordinal).Select(l => (Named(names, l.ComponentCode, offer.Language), l.Amount, l.CurrencyCode))])
            : null;
    }

    private static string Named(Dictionary<string, JsonDocument> names, string code, string language) =>
        names.TryGetValue(code, out var name) ? RecruitmentText.In(name.RootElement, language) ?? code : code;

    /// <summary>The names of the pay items of an offer by their code: a candidate reads "Basic salary", not the code of the pay set-up (G15).</summary>
    private Task<Dictionary<string, JsonDocument>> ComponentNamesAsync(Guid applicationId, IReadOnlyList<OfferLine> lines, CancellationToken ct) =>
        RecruitmentText.ComponentNamesAsync(db, applicationId, [.. lines.Select(l => l.ComponentCode)], ct);

    private async Task<OfferTemplate?> TemplateAsync(string? code, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        var item = (await options.ItemsAsync(RecruitmentNames.OfferTemplateList, activeOnly: true, ct).ConfigureAwait(false)).FirstOrDefault(i => i.Code == code);
        return item is null ? null : new OfferTemplate(Attr(item.Attributes, "termsEn"), Attr(item.Attributes, "termsUr"));
    }

    private static string? Attr(JsonElement attributes, string name) =>
        attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The candidates' names as the caller may read them (hidden: absent, masked: masked); the access log records the fields actually shown, once a day for a list (R-533).</summary>
    internal const string OwnCandidate = "errors.hrm.offer.own_candidate";

    /// <summary>The user of the employment an internal candidate applied from; null for an outside candidate (review S1.66d H3, FR-XM-32).</summary>
    internal async Task<Guid?> CandidateUserAsync(Guid candidateId, CancellationToken ct)
    {
        var employment = await db.Set<Candidate>().AsNoTracking().Where(c => c.Id == candidateId).Select(c => c.EmploymentId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return employment is null ? null : await db.Set<Employment>().AsNoTracking().Where(e => e.Id == employment).Select(e => e.UserRef).FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Whether the offer is made to the person who is signed in, whatever employment of theirs the application named (FR-XM-32).</summary>
    private async Task<bool> IsCandidateAsync(Guid candidateId, CancellationToken ct) =>
        (await OwnApplications.CandidatesAsync(db, actor.UserId, ct).ConfigureAwait(false)).Contains(candidateId);

    private async Task<Dictionary<Guid, string?>> ShapedNamesAsync(IEnumerable<Guid> candidateIds, CancellationToken ct)
    {
        var ids = candidateIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await db.Set<Candidate>().AsNoTracking().Where(c => ids.Contains(c.Id)).Select(c => new { c.Id, c.FirstName, c.LastName }).ToListAsync(ct).ConfigureAwait(false);
        var maps = await CandidateFieldReads.MapsAsync(db, fields, scope, ids, ct).ConfigureAwait(false);
        var shaped = new List<JsonObject>();
        var shownMaps = new List<FieldAccessMap>();
        var names = new Dictionary<Guid, string?>();
        foreach (var c in rows)
        {
            var node = CandidateFieldReads.Shape(new JsonObject { ["id"] = c.Id, ["firstName"] = c.FirstName, ["lastName"] = c.LastName }, maps, c.Id);
            names[c.Id] = CandidateFieldReads.NameOf(node);
            if (maps.TryGetValue(c.Id, out var map))
            {
                shaped.Add(node);
                shownMaps.Add(map);
            }
        }

        var shown = CandidateFieldReads.Shown(shaped, shownMaps);
        if (shown.Count > 0)
        {
            await accessLog.RecordAsync("hrm.candidates", null, shown, "view", shaped.Count, ct).ConfigureAwait(false);
        }

        return names;
    }

    internal static decimal Decimal(EffectiveSetting setting) => setting.Value.ValueKind switch
    {
        JsonValueKind.Number => setting.Value.GetDecimal(),
        JsonValueKind.String when decimal.TryParse(setting.Value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
        _ => 0m,
    };

    private async Task<object> BodyAsync(Offer o, CancellationToken ct)
    {
        var of = await db.Set<JobApplication>().AsNoTracking().FirstAsync(a => a.Id == o.ApplicationId, ct).ConfigureAwait(false);
        var zone = await applier.ZoneAsync(of.CompanyId, ct).ConfigureAwait(false);
        var names = await RecruitmentText.ComponentNamesAsync(db, o.ApplicationId, await db.Set<OfferLine>().AsNoTracking().Where(l => l.OfferId == o.Id).Select(l => l.ComponentCode).ToListAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        var amounts = await permissions.HasPermissionAsync(RecruitmentPermissions.OffersReadAmounts, ct).ConfigureAwait(false)
            && await scope.HoldsForAsync(of, RecruitmentPermissions.OffersReadAmounts, Source, ct).ConfigureAwait(false); // for this application (S1.84c, R-2600)
        var lines = await db.Set<OfferLine>().AsNoTracking().Where(l => l.OfferId == o.Id).OrderBy(l => l.ComponentCode).ToListAsync(ct).ConfigureAwait(false);
        if (amounts)
        {
            await accessLog.RecordAsync("hrm.offer_lines", o.Id, ["amount"], "view", lines.Count, ct).ConfigureAwait(false);
        }

        // Review S1.66d M1: the stored terms hold every amount and the candidate's full name, so they follow both rules: only with read_amounts, and only when the candidate field plan shows the whole name.
        string? terms = null;
        if (amounts && o.TermsText is not null)
        {
            var candidateRow = await db.Set<Candidate>().AsNoTracking().Where(c => c.Id == o.CandidateId).Select(c => new { c.FirstName, c.LastName }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            var shown = (await ShapedNamesAsync([o.CandidateId], ct).ConfigureAwait(false)).GetValueOrDefault(o.CandidateId);
            if (candidateRow is not null && shown == candidateRow.FirstName + " " + candidateRow.LastName)
            {
                terms = o.TermsText;
            }
        }

        var move = await MoveOfAsync(o, ct).ConfigureAwait(false);
        var compensationState = await PayStateAsync(o, lines.Count > 0, move, ct).ConfigureAwait(false);
        return new
        {
            id = o.Id, applicationId = o.ApplicationId, candidateId = o.CandidateId, version = o.Version, previousOfferId = o.PreviousOfferId, status = o.Status, jobTitle = o.JobTitle,
            startDate = o.StartDate, expiresAt = o.ExpiresAt, expiresOn = RecruitmentDays.Of(o.ExpiresAt, zone), language = o.Language, termsTemplateCode = o.TermsTemplateCode, termsText = terms, documentSha256 = o.DocumentSha256,
            workflowInstanceId = o.WorkflowInstanceId, submittedAt = o.SubmittedAt, decidedAt = o.DecidedAt, endReason = o.EndReason, sentAt = o.SentAt, respondedAt = o.RespondedAt,
            declineReason = o.DeclineReason, acceptedEvidence = o.Evidence is null ? null : new { acceptedAt = o.RespondedAt, documentSha256 = o.DocumentSha256, qualifiedSignature = false },
            countersignedAt = o.CountersignedAt, countersignedBy = o.CountersignedBy, employmentId = o.EmploymentId, hiredAt = o.HiredAt, compensationAssigned = compensationState == OfferPayStates.Assigned, compensationState,
            moveState = move switch { null => null, EventStanding.Waiting => OfferMoveStates.Waiting, EventStanding.Stands => OfferMoveStates.Done, _ => OfferMoveStates.Refused },
            amountsShown = amounts,
            lines = lines.Select(l => new { id = l.Id, componentCode = l.ComponentCode, name = names.GetValueOrDefault(l.ComponentCode)?.RootElement, amount = amounts ? l.Amount.ToString("0.####", CultureInfo.InvariantCulture) : null, currencyCode = l.CurrencyCode, note = l.Note }),
            rowVersion = o.RowVersion,
        };
    }

    private static PeopleResult? Refusal(Npgsql.PostgresException pg) => pg.ConstraintName switch
    {
        "ck_offers_rules" => PeopleResult.Conflict(BadStatus),
        "ck_offer_lines_rules" => PeopleResult.Conflict(NotDraft),
        "uq_offers_application_id_version" => PeopleResult.Conflict(LiveExists),
        _ => null,
    };

    private sealed record OfferTemplate(string? En, string? Ur)
    {
        // A language without a text of its own has no terms: the English text is never sent in place of an Urdu one (review S1.66c L4).
        public string? Terms(string language) => language == "ur" ? Ur : En;
    }
}

/// <summary>Names in two languages as recruitment shows them.</summary>
internal static class RecruitmentText
{
    /// <summary>The text in a language, else the English one, else none.</summary>
    public static string? In(JsonElement names, string language) =>
        names.ValueKind != JsonValueKind.Object ? null
        : names.TryGetProperty(language, out var own) && own.GetString() is { Length: > 0 } text ? text
        : names.TryGetProperty("en", out var en) && en.GetString() is { Length: > 0 } english ? english : null;

    public static async Task<Dictionary<string, JsonDocument>> ComponentNamesAsync(HrmDbContext db, Guid applicationId, IReadOnlyList<string> codes, CancellationToken ct) =>
        await (from c in db.Set<PayComponent>().AsNoTracking()
               join a in db.Set<JobApplication>().AsNoTracking() on c.CompanyId equals a.CompanyId
               where a.Id == applicationId && !c.IsDeleted && codes.Contains(c.Code)
               select new { c.Code, c.NameI18n }).ToDictionaryAsync(c => c.Code, c => c.NameI18n, StringComparer.Ordinal, ct).ConfigureAwait(false);
}

/// <summary>The text and the canonical form of an offer: what the candidate reads and what the acceptance's hash covers (R-1172).</summary>
internal static class OfferText
{
    /// <summary>The end of an offer as the candidate reads it: the company's own date and time with the name of its time zone (R-3532).</summary>
    public static string Moment(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " (" + zone.Id + ")";

    public static string Terms(string template, string candidateName, string jobTitle, DateOnly start, string expires, IReadOnlyList<(string Code, decimal Amount, string Currency)> lines)
    {
        var text = template
            .Replace("{candidate_name}", candidateName, StringComparison.Ordinal)
            .Replace("{job_title}", jobTitle, StringComparison.Ordinal)
            .Replace("{start_date}", start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{expires}", expires, StringComparison.Ordinal)
            .Replace("{lines}", string.Join("\n", lines.Select(l => l.Code + ": " + l.Amount.ToString("0.####", CultureInfo.InvariantCulture) + " " + l.Currency)), StringComparison.Ordinal);
        return text;
    }

    /// <summary>The offer as one canonical JSON text: fixed key order, exact decimals, lines by component code.</summary>
    public static string Canonical(Offer o, IEnumerable<OfferLine> lines) => new JsonObject
    {
        ["offerId"] = o.Id.ToString(),
        ["version"] = o.Version,
        ["jobTitle"] = o.JobTitle,
        ["startDate"] = o.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["expiresAt"] = o.ExpiresAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        ["language"] = o.Language,
        ["terms"] = o.TermsText,
        ["lines"] = new JsonArray([.. lines.OrderBy(l => l.ComponentCode, StringComparer.Ordinal).Select(l => (JsonNode)new JsonObject
        {
            ["component"] = l.ComponentCode,
            ["amount"] = l.Amount.ToString("0.0000", CultureInfo.InvariantCulture),
            ["currency"] = l.CurrencyCode,
        })]),
    }.ToJsonString();

    public static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
