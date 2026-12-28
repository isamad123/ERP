using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The candidate's own privacy actions on the careers page (slice S1.66c; BR-12, FR-HRM-REC-09, REC-12): consent to reference checks (R-1176), a copy of their own data and erasure on their
/// request. The same gate, session and uniform answers as the rest of the public service; erasure is the retention job's own anonymisation (<see cref="CandidateRetention"/>).
/// </summary>
internal sealed partial class CareersService
{
    private const int MessageLimit = 500;
    private static readonly string[] Withheld = ["national_identifier", "interview_scorecards", "reference_check_results", "recruiter_notes"];

    public async Task<CareersResult> ReferenceConsentAsync(CareersCaller caller, string? session, ReferenceConsentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        if (await gate.EnterAsync(caller.Address, ListWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var account = await AccountAsync(session, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new CareersResult(401, Error: SessionEnded);
        }

        var s = gate.Current!;
        if (request.Action is not ("give" or "withdraw"))
        {
            return CareersResult.Invalid("errors.data.invalid_request");
        }

        if (!string.Equals(request.NoticeVersion, s.NoticeVersion, StringComparison.Ordinal))
        {
            return CareersResult.Invalid(NoticeChanged);
        }

        var now = clock.UtcNow;
        var ring = await retention.GroupAsync(account.CandidateId, cancellationToken).ConfigureAwait(false);
        var last = await db.Set<CandidateConsent>().AsNoTracking().Where(c => ring.Contains(c.CandidateId) && c.Kind == OfferCodes.ReferenceConsent)
            .MaxAsync(c => (DateTimeOffset?)c.GivenAt, cancellationToken).ConfigureAwait(false);
        if (last >= now)
        {
            now = last.Value.AddMilliseconds(1);
        }

        var given = await ReferenceStateAsync(account.CandidateId, cancellationToken).ConfigureAwait(false);
        if (request.Action == "give" && !given)
        {
            db.Add(Consent(account.CandidateId, OfferCodes.ReferenceConsent, RecruitmentCodes.Given, s.NoticeVersion, null, now, null));
        }
        else if (request.Action == "withdraw" && given)
        {
            db.Add(Consent(account.CandidateId, OfferCodes.ReferenceConsent, RecruitmentCodes.WithdrawnAction, s.NoticeVersion, null, now, null));
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new CareersResult(200, new { given = await ReferenceStateAsync(account.CandidateId, cancellationToken).ConfigureAwait(false) });
    }

    public async Task<CareersResult> ExportAsync(CareersCaller caller, string? session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, CodeWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var account = await AccountAsync(session, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new CareersResult(401, Error: SessionEnded);
        }

        var ring = await retention.GroupAsync(account.CandidateId, cancellationToken).ConfigureAwait(false);
        var candidates = await db.Set<Candidate>().AsNoTracking().Where(c => ring.Contains(c.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var applications = await (from a in db.Set<JobApplication>().AsNoTracking()
                                  join p in db.Set<JobPosting>().AsNoTracking() on a.PostingId equals p.Id
                                  where ring.Contains(a.CandidateId)
                                  orderby a.SubmittedAt
                                  select new { a.Id, p.Title, a.Status, a.SubmittedAt, a.DispositionReason }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var applicationIds = applications.Select(a => a.Id).ToList();
        var answers = await db.Set<ApplicationAnswer>().AsNoTracking().Where(a => applicationIds.Contains(a.ApplicationId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var consents = await db.Set<CandidateConsent>().AsNoTracking().Where(c => ring.Contains(c.CandidateId)).OrderBy(c => c.GivenAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        // Review S1.66d L4: only an offer that was sent to the candidate is theirs to read; a draft, a pending or a refused one never reached them.
        var offers = await db.Set<Offer>().AsNoTracking().Where(o => ring.Contains(o.CandidateId) && o.SentAt != null).OrderBy(o => o.CreatedAt).ToListAsync(cancellationToken).ConfigureAwait(false);
        var offerIds = offers.Select(o => o.Id).ToList();
        var lines = await db.Set<OfferLine>().AsNoTracking().Where(l => offerIds.Contains(l.OfferId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        // The messages sent to the candidate's address(es): the event, the way, how it ended and when; never a link or code (review S1.66c M1, R-1323).
        var sent = await messageLog.ForRecipientsAsync([.. candidates.Select(c => c.Email)], MessageLimit, cancellationToken, "hrm.candidate.").ConfigureAwait(false);
        return new CareersResult(200, new
        {
            candidates = candidates.Select(c => new
            {
                c.FirstName, c.LastName, c.Email, c.Phone, c.City, nationalIdKind = c.NationalIdKind, nationalIdLast4 = c.NationalIdLast4, profile = c.Profile?.RootElement.Clone(), c.Source, c.LastAppliedAt,
            }),
            applications = applications.Select(a => new
            {
                postingTitle = a.Title, a.Status, a.SubmittedAt, reason = a.DispositionReason,
                answers = answers.Where(x => x.ApplicationId == a.Id && x.Value is not null).Select(x => new { questionId = x.QuestionId, value = x.Value!.RootElement.Clone() }),
            }),
            consents = consents.Select(c => new { c.Kind, c.Action, c.NoticeVersion, c.GivenAt, c.ExpiresAt, c.Channel }),
            offers = offers.Select(o => new
            {
                o.Version, o.Status, o.JobTitle, o.StartDate, o.ExpiresAt, terms = o.TermsText, o.SentAt, o.RespondedAt, declineReason = o.DeclineReason,
                lines = lines.Where(l => l.OfferId == o.Id).Select(l => new { l.ComponentCode, amount = l.Amount.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture), l.CurrencyCode }),
            }),
            messages = sent.Select(m => new { eventCode = m.EventCode, channel = m.Channel, status = m.Status, at = m.At }),
            withheld = Withheld,
        });
    }

    public async Task<CareersResult> EraseAsync(CareersCaller caller, string? session, ErasureRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        if (await gate.EnterAsync(caller.Address, CodeWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var account = await AccountAsync(session, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new CareersResult(401, Error: SessionEnded);
        }

        if (!string.Equals(request.Confirm?.Trim(), "erase", StringComparison.OrdinalIgnoreCase))
        {
            return CareersResult.Invalid("errors.hrm.careers.erase_confirm");
        }

        var result = await retention.AnonymiseAsync(account.CandidateId, "erasure: the candidate's own request", PublicRequestActor.SystemUserId, cancellationToken).ConfigureAwait(false);
        return result.Refusal switch
        {
            null => new CareersResult(200, new { erased = true }),
            CandidateRetention.AlreadyErased => new CareersResult(401, Error: SessionEnded),
            { } key => new CareersResult(409, Error: key),
        };
    }

    /// <summary>The latest decision about reference checks of the candidate and the rows merged with them, who are one person (R-936, R-3162).</summary>
    private async Task<bool> ReferenceStateAsync(Guid candidateId, CancellationToken ct)
    {
        var ring = await retention.GroupAsync(candidateId, ct).ConfigureAwait(false);
        var last = await db.Set<CandidateConsent>().AsNoTracking().Where(c => ring.Contains(c.CandidateId) && c.Kind == OfferCodes.ReferenceConsent)
            .OrderByDescending(c => c.GivenAt).ThenByDescending(c => c.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return last is { Action: RecruitmentCodes.Given };
    }

    /// <summary>Marks the candidate's (and merged rows') pool memberships ended in the caller's save: a withdrawn consent leaves no one searchable (BR-12).</summary>
    private async Task RemoveMembersAsync(Guid candidateId, DateTimeOffset now, CancellationToken ct)
    {
        var ring = await retention.GroupAsync(candidateId, ct).ConfigureAwait(false);
        foreach (var member in await db.Set<TalentPoolMember>().Where(m => ring.Contains(m.CandidateId) && m.RemovedAt == null).ToListAsync(ct).ConfigureAwait(false))
        {
            member.RemovedAt = now;
            member.RemovedReason = "consent_withdrawn";
            EmploymentApplier.Bump(member, now, PublicRequestActor.SystemUserId);
        }
    }
}
