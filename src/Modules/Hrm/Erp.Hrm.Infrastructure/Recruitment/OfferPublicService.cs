using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The public offer page (slice S1.66 Build item 17, finding 8; FR-HRM-REC-10; D-02). The offer is found by its single-use link alone: the link's token is 128 random bits, kept only as a
/// keyed hash, and ends when the offer is answered, replaced, withdrawn or expired. An unknown or ended link answers the same "not found", and asking for a code answers the same
/// whether or not the link is good. Accepting or declining needs the link and a one-time code e-mailed to the candidate's own verified address (never one the caller names; at most
/// five wrong tries per code, five codes an hour); an acceptance also needs the typed words of consent. The evidence recorded is the time, the caller's address, that the code
/// was checked and the SHA-256 of the offer text and lines; the record states that it is not a qualified electronic signature. Nothing here takes a tenant, company or user id.
/// </summary>
internal sealed class OfferPublicService(HrmDbContext db, IClock clock, CareersGate gate, CareersKeys keys, IDirectEmails emails) : IOfferPublicService
{
    private const int ViewWeight = 1;
    private const int CodeWeight = 3;
    public const string CodeInvalid = CareersService.CodeInvalid;
    public const string Gone = "errors.hrm.offer.no_longer_open";
    public const string AcceptWords = "errors.hrm.offer.accept_words";

    public async Task<CareersResult> ViewAsync(CareersCaller caller, string token, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, ViewWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var found = await FindAsync(token, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return CareersResult.NotFound;
        }

        var (offer, candidate, _) = found.Value;
        if (offer.ExpiresAt <= clock.UtcNow)
        {
            return new CareersResult(410, Error: Gone);
        }

        var lines = await db.Set<OfferLine>().AsNoTracking().Where(l => l.OfferId == offer.Id).OrderBy(l => l.ComponentCode).ToListAsync(cancellationToken).ConfigureAwait(false);
        var application = await db.Set<JobApplication>().AsNoTracking().FirstAsync(a => a.Id == offer.ApplicationId, cancellationToken).ConfigureAwait(false);
        var posting = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == application.PostingId, cancellationToken).ConfigureAwait(false);
        return new CareersResult(200, new
        {
            firstName = candidate.FirstName,
            postingTitle = posting.Title,
            jobTitle = offer.JobTitle,
            startDate = offer.StartDate,
            expiresAt = offer.ExpiresAt,
            language = offer.Language,
            terms = offer.TermsText,
            lines = lines.Select(l => new { componentCode = l.ComponentCode, amount = l.Amount.ToString("0.####", CultureInfo.InvariantCulture), currencyCode = l.CurrencyCode }),
            documentSha256 = offer.DocumentSha256,
            qualifiedSignature = false,
        });
    }

    public async Task<CareersResult> CodeAsync(CareersCaller caller, string token, OfferCodeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        if (await gate.EnterAsync(caller.Address, CodeWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (!string.IsNullOrEmpty(request.Website))
        {
            return CareersResult.Received;
        }

        var found = await FindAsync(token, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;
        if (found is null || found.Value.Offer.ExpiresAt <= now)
        {
            return CareersResult.Received; // the same answer for a good link and a bad one
        }

        var (offer, candidate, _) = found.Value;
        var recent = await db.Set<CandidateVerification>().AsNoTracking().CountAsync(v => v.EmailHash == candidate.EmailHash && v.Purpose == OfferCodes.PurposeOffer && v.CreatedAt > now.AddHours(-1), cancellationToken).ConfigureAwait(false);
        if (recent >= RecruitmentRules.CodesPerHour)
        {
            return new CareersResult(429, Error: "errors.hrm.careers.too_many", RetryAfter: 3600);
        }

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var id = Guid.CreateVersion7(now);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Set<CandidateVerification>().Where(v => v.ExpiresAt < now.AddDays(-1)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        db.Add(new CandidateVerification
        {
            Id = id,
            EmailHash = candidate.EmailHash,
            Purpose = OfferCodes.PurposeOffer,
            CodeHash = await keys.HashAsync(id.ToString("N") + ":" + code, CareersKeys.CodePurpose, cancellationToken).ConfigureAwait(false),
            ExpiresAt = now.AddMinutes(RecruitmentRules.CodeMinutes),
            Attempts = 0,
            CreatedAt = now,
            CreatedBy = PublicRequestActor.SystemUserId,
            UpdatedAt = now,
            UpdatedBy = PublicRequestActor.SystemUserId,
            RowVersion = 1,
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await emails.QueueAsync(new DirectEmail(candidate.Email, RecruitmentNames.OfferCodeEvent, null, offer.Language,
            new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["minutes"] = JsonSerializer.SerializeToElement(RecruitmentRules.CodeMinutes) },
            new Dictionary<string, string>(StringComparer.Ordinal) { ["code"] = code }), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return CareersResult.Received;
    }

    public async Task<CareersResult> DecideAsync(CareersCaller caller, string token, OfferDecisionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        if (await gate.EnterAsync(caller.Address, CodeWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (!string.IsNullOrEmpty(request.Website))
        {
            return CareersResult.Invalid(CodeInvalid);
        }

        if (request.Decision is not (OfferCodes.Accept or OfferCodes.Decline))
        {
            return CareersResult.Invalid("errors.data.invalid_request");
        }

        var found = await FindAsync(token, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return CareersResult.NotFound;
        }

        var now = clock.UtcNow;
        var (offer, candidate, _) = found.Value;
        if (offer.ExpiresAt <= now)
        {
            await OfferExpiry.ExpireAsync(db, offer.Id, now, PublicRequestActor.SystemUserId, cancellationToken).ConfigureAwait(false);
            return new CareersResult(410, Error: Gone);
        }

        var reason = request.Reason?.Trim();
        if (reason is { Length: > OfferRules.ReasonLength })
        {
            return CareersResult.Invalid("errors.data.invalid_request", new Dictionary<string, string[]> { ["reason"] = [RecruitmentErrors.TooLong] });
        }

        if (request.Decision == OfferCodes.Accept && !OfferRules.AcceptWordsMatch(request.Consent))
        {
            return CareersResult.Invalid(AcceptWords);
        }

        var verification = await CheckCodeAsync(candidate.EmailHash, request.Code, cancellationToken).ConfigureAwait(false);
        if (verification is null)
        {
            return CareersResult.Invalid(CodeInvalid);
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.offers where id = {offer.Id} for update", cancellationToken).ConfigureAwait(false);
        var row = await db.Set<Offer>().FirstAsync(o => o.Id == offer.Id, cancellationToken).ConfigureAwait(false);
        if (row.Status != OfferCodes.Sent || row.TokenHash is null || row.ExpiresAt <= now)
        {
            return new CareersResult(410, Error: Gone); // answered, replaced or withdrawn meanwhile
        }

        if (!await SpendCodeAsync(verification.Value, cancellationToken).ConfigureAwait(false))
        {
            return CareersResult.Invalid(CodeInvalid);
        }

        var accepted = request.Decision == OfferCodes.Accept;
        row.Status = accepted ? OfferCodes.Accepted : OfferCodes.Declined;
        row.RespondedAt = now;
        row.TokenHash = null; // the link answers once
        row.DeclineReason = accepted ? null : (string.IsNullOrEmpty(reason) ? null : reason);
        row.Evidence = JsonSerializer.SerializeToDocument(new
        {
            decision = request.Decision,
            at = now,
            address = caller.Address is { Length: <= 64 } a ? a : null,
            codeChecked = true,
            documentSha256 = row.DocumentSha256,
            words = accepted ? request.Consent?.Trim() : null,
            qualifiedSignature = false,
        }, RecruitmentSupport.Web);
        EmploymentApplier.Bump(row, now, PublicRequestActor.SystemUserId);
        if (!accepted)
        {
            var application = await db.Set<JobApplication>().FirstAsync(a => a.Id == row.ApplicationId, cancellationToken).ConfigureAwait(false);
            if (application.Status == OfferCodes.Offered)
            {
                application.Status = RecruitmentCodes.Active;
                EmploymentApplier.Bump(application, now, PublicRequestActor.SystemUserId);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var posting = await (from ap in db.Set<JobApplication>().AsNoTracking() join p in db.Set<JobPosting>().AsNoTracking() on ap.PostingId equals p.Id where ap.Id == row.ApplicationId select p.Title)
            .FirstAsync(cancellationToken).ConfigureAwait(false);
        await emails.QueueAsync(new DirectEmail(candidate.Email, RecruitmentNames.OfferDecidedEvent, null, row.Language,
            new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["posting_title"] = JsonSerializer.SerializeToElement(posting),
                ["decision"] = JsonSerializer.SerializeToElement(row.Language == "ur" ? (accepted ? "قبول" : "انکار") : (accepted ? "accepted" : "declined")),
            }), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new CareersResult(200, new { status = row.Status, respondedAt = now, documentSha256 = row.DocumentSha256 });
    }

    /// <summary>The sent offer of a link, its candidate and the token's hash; null for anything else (one answer for all).</summary>
    private async Task<(Offer Offer, Candidate Candidate, byte[] Hash)?> FindAsync(string? token, CancellationToken ct)
    {
        if (!OfferRules.IsToken(token))
        {
            return null;
        }

        var hash = await keys.HashAsync(token!, OfferService.TokenPurpose, ct).ConfigureAwait(false);
        var offer = await db.Set<Offer>().AsNoTracking().FirstOrDefaultAsync(o => o.TokenHash == hash && o.Status == OfferCodes.Sent, ct).ConfigureAwait(false);
        if (offer is null)
        {
            return null;
        }

        var candidate = await db.Set<Candidate>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == offer.CandidateId && c.AnonymisedAt == null, ct).ConfigureAwait(false);
        return candidate is null ? null : (offer, candidate, hash);
    }

    private async Task<Guid?> CheckCodeAsync(byte[] emailHash, string? code, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var row = await db.Set<CandidateVerification>().AsNoTracking()
            .Where(v => v.EmailHash == emailHash && v.Purpose == OfferCodes.PurposeOffer && v.ConsumedAt == null && v.ExpiresAt > now && v.Attempts < RecruitmentRules.CodeAttempts)
            .OrderByDescending(v => v.CreatedAt).Select(v => new { v.Id, v.CodeHash }).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var taken = await db.Set<CandidateVerification>()
            .Where(v => v.Id == row.Id && v.ConsumedAt == null && v.Attempts < RecruitmentRules.CodeAttempts)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.Attempts, v => v.Attempts + 1).SetProperty(v => v.UpdatedAt, now).SetProperty(v => v.RowVersion, v => v.RowVersion + 1), ct)
            .ConfigureAwait(false);
        if (taken != 1)
        {
            return null;
        }

        var given = code?.Trim() ?? string.Empty;
        var expected = await keys.HashAsync(row.Id.ToString("N") + ":" + given, CareersKeys.CodePurpose, ct).ConfigureAwait(false);
        return given.Length == 6 && CryptographicOperations.FixedTimeEquals(expected, row.CodeHash) ? row.Id : null;
    }

    private async Task<bool> SpendCodeAsync(Guid verificationId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        return await db.Set<CandidateVerification>().Where(v => v.Id == verificationId && v.ConsumedAt == null && v.ExpiresAt > now)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.ConsumedAt, now).SetProperty(v => v.UpdatedAt, now).SetProperty(v => v.RowVersion, v => v.RowVersion + 1), ct).ConfigureAwait(false) == 1;
    }
}

/// <summary>Expires sent offers whose date has passed (slice S1.66 item 16): the link ends and the application is open again. Shared by the hourly job and the public page.</summary>
internal static class OfferExpiry
{
    public static async Task<bool> ExpireAsync(HrmDbContext db, Guid offerId, DateTimeOffset now, Guid actor, CancellationToken ct)
    {
        await using var tx = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.offers where id = {offerId} for update", ct).ConfigureAwait(false);
        var offer = await db.Set<Offer>().FirstOrDefaultAsync(o => o.Id == offerId, ct).ConfigureAwait(false);
        if (offer is null || offer.Status != OfferCodes.Sent || offer.ExpiresAt > now)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return false;
        }

        offer.Status = OfferCodes.Expired;
        offer.TokenHash = null;
        EmploymentApplier.Bump(offer, now, actor);
        var application = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == offer.ApplicationId, ct).ConfigureAwait(false);
        if (application is { Status: OfferCodes.Offered })
        {
            application.Status = RecruitmentCodes.Active;
            EmploymentApplier.Bump(application, now, actor);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }
}

/// <summary>The job <c>hrm.offer_expiry</c> (slice S1.66 item 16): every hour, sent offers past their expiry become expired.</summary>
internal sealed class OfferExpiryJob(IClock clock) : IJobHandler
{
    public string Code => RecruitmentNames.OfferExpiryJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var db = job.Services.GetRequiredService<HrmDbContext>();
        var actor = job.Services.GetRequiredService<ICurrentActor>().UserId;
        var now = clock.UtcNow;
        var due = await db.Set<Offer>().AsNoTracking().Where(o => o.Status == OfferCodes.Sent && o.ExpiresAt <= now).OrderBy(o => o.ExpiresAt).Select(o => o.Id).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        var expired = 0;
        foreach (var id in due)
        {
            if (await OfferExpiry.ExpireAsync(db, id, now, actor, cancellationToken).ConfigureAwait(false))
            {
                expired++;
            }
        }

        await job.LogAsync("info", $"{expired} offers expired.", cancellationToken).ConfigureAwait(false);
    }
}
