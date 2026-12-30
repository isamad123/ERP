using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Notifications;
using Erp.Kernel.Contracts.Org;
using Erp.Kernel.Contracts.Privacy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The public careers service (slice S1.66 Build items 3 to 5; FR-HRM-REC-03, REC-04, BR-12; D-02). The customer is the one the host name resolved; nothing here
/// takes a tenant, company or user id from the request, only a posting's random public id. Every call passes <see cref="CareersGate"/> first. An unknown,
/// closed, draft or internal posting, and a malformed id, all answer the same "not found". A form token (issued with a posting's form, or with the site for an
/// account) must be at least a few seconds and at most two hours old, and a hidden field a person never fills (<c>website</c>) makes the call do nothing while
/// it answers as if it had worked. An application is stored only after the candidate's consent to the notice in force and a one-time code sent to the e-mail
/// address (finding 4): the code is checked first (a wrong one counts against it and the account), then the files are stored and scanned (an infected one
/// stops the application and its files are destroyed), then the candidate, consent, account, application, answers and the confirmation e-mail are written in one
/// transaction. The candidate's own pages use a session sent in a header, never a cookie. No personal value is written to a log, an event or an e-mail beyond the
/// posting title.
/// </summary>
internal sealed partial class CareersService(
    HrmDbContext db,
    IClock clock,
    CareersGate gate,
    CareersKeys keys,
    IOrgStructure org,
    IDirectEmails emails,
    IAttachmentUploader uploader,
    IPersonalFiles personalFiles,
    IFieldEncryptorProvider encryptors,
    ApplicationUploading uploading,
    CandidateRetention retention,
    IOutboundMessageLog messageLog,
    IJobBoardPublisher publisher,
    EmploymentApplier applier,
    Erp.Kernel.Contracts.Metadata.IOptionListReader optionLists) : ICareersService
{
    public const string FormExpired = "errors.hrm.careers.form_expired";
    public const string CodeInvalid = "errors.hrm.careers.code_invalid";
    public const string NoticeChanged = "errors.hrm.careers.notice_changed";
    public const string ConsentRequired = "errors.hrm.careers.consent_required";
    public const string AlreadyApplied = "errors.hrm.careers.already_applied";
    public const string FileRejected = "errors.hrm.careers.file_rejected";
    public const string FileType = "errors.hrm.careers.file_type";
    public const string FileTooLarge = "errors.hrm.careers.file_too_large";
    public const string SessionEnded = "errors.hrm.careers.session_ended";
    public const string Locked = "errors.hrm.careers.locked";
    public const string PoolUnavailable = "errors.hrm.careers.pool_unavailable";
    public const string Busy = "errors.hrm.careers.busy";
    public const string AccountForm = "account";

    private const int ListWeight = 1;
    private const int MaxApplicationFiles = 6;
    private const long MaxApplicationData = 64 * 1024;
    private bool admitted;
    private const int CodeWeight = 3;
    private const int ProfileItems = 20;
    private const int ProfileItemLength = 200;

    // ------------------------------------------------------------------ site and postings

    public async Task<CareersResult> SiteAsync(CareersCaller caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, ListWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var s = gate.Current!;
        return new CareersResult(200, new
        {
            noticeVersion = s.NoticeVersion,
            notice = Notice(s, caller.Language),
            poolMonths = s.PoolMonths > 0 ? s.PoolMonths : (int?)null,
            accountToken = await FormTokenAsync(AccountForm, cancellationToken).ConfigureAwait(false),
        });
    }

    public async Task<CareersResult> PostingsAsync(CareersCaller caller, CareersQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(query);
        if (await gate.EnterAsync(caller.Address, ListWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var now = clock.UtcNow;
        var open = Accepting(now);
        var all = await open.Select(p => new { p.LocationId, p.OrgUnitId, p.EmploymentType }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var rows = open;
        if (query.LocationId is { } location)
        {
            rows = rows.Where(p => p.LocationId == location);
        }

        if (query.DepartmentId is { } department)
        {
            rows = rows.Where(p => p.OrgUnitId == department);
        }

        if (!string.IsNullOrWhiteSpace(query.EmploymentType))
        {
            rows = rows.Where(p => p.EmploymentType == query.EmploymentType);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim();
            if (term.Length > 100)
            {
                return CareersResult.Invalid("errors.data.invalid_request");
            }

            var pattern = global::Erp.BuildingBlocks.Infrastructure.Persistence.ListSearch.Pattern(term);
            rows = rows.Where(p => EF.Functions.ILike(global::Erp.Hrm.Infrastructure.Generated.HrmDbContext.SearchFold(p.Title), pattern, "\\"));
        }

        var page = Math.Max(1, query.Page);
        var size = Math.Clamp(query.PageSize, 1, 50);
        var total = await rows.CountAsync(cancellationToken).ConfigureAwait(false);
        var names = await NamesAsync(all.Select(a => a.LocationId), all.Select(a => (Guid?)a.OrgUnitId), caller.Language, cancellationToken).ConfigureAwait(false);
        // Under headings (R-3536) the order is that of the names in the reader's language, so the page of a list that is longer than one page is cut from the sorted whole.
        var group = gate.Current!.Group;
        List<JobPosting> items;
        if (group is "department" or "location")
        {
            var order = (await rows.Select(p => new { p.Id, p.OrgUnitId, p.LocationId, p.PublishedAt }).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Select(p => (p.Id, p.PublishedAt, Head: Name(names, group == "location" ? p.LocationId : p.OrgUnitId)))
                .OrderBy(p => p.Head is null).ThenBy(p => p.Head, StringComparer.Ordinal).ThenByDescending(p => p.PublishedAt).ThenBy(p => p.Id).Skip((page - 1) * size).Take(size).Select(p => p.Id).ToList();
            var found = await rows.Where(p => order.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken).ConfigureAwait(false);
            items = [.. order.Where(found.ContainsKey).Select(id => found[id])];
        }
        else
        {
            items = await rows.OrderByDescending(p => p.PublishedAt).ThenBy(p => p.Id).Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        var zones = await RecruitmentSupport.ZonesAsync(applier, items.Select(i => i.CompanyId), cancellationToken).ConfigureAwait(false);
        var types = await EmploymentKinds.TypesAsync(optionLists, true, cancellationToken).ConfigureAwait(false);
        return new CareersResult(200, new
        {
            total,
            page,
            pageSize = size,
            intro = caller.Language == "ur" && gate.Current.IntroUr.Length > 0 ? gate.Current.IntroUr : gate.Current.IntroEn,
            groupBy = group is "department" or "location" ? group : null,
            items = items.Select(p => new
            {
                publicId = p.PublicId, title = p.Title, location = Name(names, p.LocationId), department = Name(names, p.OrgUnitId), employmentType = TypeName(types, p.EmploymentType, caller.Language),
                language = p.Language, publishedAt = PostingAudience.Since(p.PublishedAt, p.PublicFrom), closesAt = p.ClosesAt, closesOn = RecruitmentDays.Of(p.ClosesAt, zones[p.CompanyId]), summary = Summary(p.Description),
            }),
            filters = new
            {
                locations = all.Where(a => a.LocationId != null).Select(a => a.LocationId!.Value).Distinct().Select(id => new { id, name = Name(names, id) }).OrderBy(x => x.name, StringComparer.Ordinal),
                departments = all.Select(a => a.OrgUnitId).Distinct().Select(id => new { id, name = Name(names, id) }).OrderBy(x => x.name, StringComparer.Ordinal),
                employmentTypes = all.Where(a => a.EmploymentType != null).Select(a => a.EmploymentType!).Distinct().Order(StringComparer.Ordinal),
                employmentTypeNames = all.Where(a => a.EmploymentType != null).Select(a => a.EmploymentType!).Distinct().ToDictionary(t => t, t => TypeName(types, t, caller.Language)),
            },
        }, Cacheable: true);
    }

    public async Task<CareersResult> PostingAsync(CareersCaller caller, string publicId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, ListWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var posting = await PublicPostingAsync(publicId, cancellationToken).ConfigureAwait(false);
        if (posting is null)
        {
            return CareersResult.NotFound;
        }

        var names = await NamesAsync([posting.LocationId], [posting.OrgUnitId], caller.Language, cancellationToken).ConfigureAwait(false);
        var types = await EmploymentKinds.TypesAsync(optionLists, true, cancellationToken).ConfigureAwait(false);
        return new CareersResult(200, new
        {
            publicId = posting.PublicId,
            title = posting.Title,
            description = RichText.Sanitize(posting.Description),
            location = Name(names, posting.LocationId),
            department = Name(names, posting.OrgUnitId),
            employmentType = TypeName(types, posting.EmploymentType, caller.Language),
            language = posting.Language,
            publishedAt = PostingAudience.Since(posting.PublishedAt, posting.PublicFrom),
            closesAt = posting.ClosesAt,
            closesOn = RecruitmentDays.Of(posting.ClosesAt, await applier.ZoneAsync(posting.CompanyId, cancellationToken).ConfigureAwait(false)),
        }, Cacheable: true);
    }

    public async Task<CareersResult> FormAsync(CareersCaller caller, string publicId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, ListWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var posting = await PublicPostingAsync(publicId, cancellationToken).ConfigureAwait(false);
        if (posting is null)
        {
            return CareersResult.NotFound;
        }

        var s = gate.Current!;
        var questions = await db.Set<PostingQuestion>().AsNoTracking().Where(q => q.PostingId == posting.Id).OrderBy(q => q.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new CareersResult(200, new
        {
            formToken = await FormTokenAsync(posting.PublicId, cancellationToken).ConfigureAwait(false),
            noticeVersion = s.NoticeVersion,
            notice = Notice(s, caller.Language),
            poolMonths = s.PoolMonths > 0 ? s.PoolMonths : (int?)null,
            uploadMaxMb = s.UploadMaxMb,
            nationalIdKinds = s.NationalIdKinds,
            questions = questions.Select(q => new
            {
                id = q.Id, kind = q.Kind, required = q.Required, text = q.TextI18n.RootElement, options = q.Options?.RootElement,
            }),
        });
    }

    // ------------------------------------------------------------------ e-mail codes

    public async Task<CareersResult> SendCodeAsync(CareersCaller caller, CodeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(request);
        if (await gate.EnterAsync(caller.Address, CodeWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (!string.IsNullOrEmpty(request.Website))
        {
            return CareersResult.Received; // the honeypot: a person never fills it; the bot learns nothing
        }

        var purpose = request.Purpose;
        if (purpose is not (RecruitmentCodes.PurposeApply or RecruitmentCodes.PurposeSignIn) || string.IsNullOrEmpty(request.For)
            || (purpose == RecruitmentCodes.PurposeSignIn) != (request.For == AccountForm))
        {
            return CareersResult.Invalid("errors.data.invalid_request");
        }

        if (!await FormTokenValidAsync(request.For, request.FormToken, cancellationToken).ConfigureAwait(false))
        {
            return CareersResult.Invalid(FormExpired);
        }

        var email = RecruitmentRules.NormalizeEmail(request.Email);
        if (email is null)
        {
            return CareersResult.Invalid("errors.data.invalid_request", new Dictionary<string, string[]> { ["email"] = [RecruitmentErrors.Invalid] });
        }

        if (purpose == RecruitmentCodes.PurposeApply && await PublicPostingAsync(request.For, cancellationToken).ConfigureAwait(false) is null)
        {
            return CareersResult.NotFound;
        }

        var now = clock.UtcNow;
        var emailHash = await keys.HashAsync(email, CareersKeys.EmailPurpose, cancellationToken).ConfigureAwait(false);
        var recent = await db.Set<CandidateVerification>().AsNoTracking()
            .CountAsync(v => v.EmailHash == emailHash && v.Purpose == purpose && v.CreatedAt > now.AddHours(-1), cancellationToken).ConfigureAwait(false);
        if (recent >= RecruitmentRules.CodesPerHour)
        {
            return new CareersResult(429, Error: "errors.hrm.careers.too_many", RetryAfter: 3600);
        }

        // Review S1.66 M1: an address without an account gets a code row too (it is never e-mailed), so the hourly limit trips the same way for every address
        // and the answer never tells whether the address has applied.
        var send = purpose != RecruitmentCodes.PurposeSignIn
            || await (from a in db.Set<CandidateAccount>().AsNoTracking() join c in db.Set<Candidate>().AsNoTracking() on a.CandidateId equals c.Id where c.EmailHash == emailHash select a.Id)
                .AnyAsync(cancellationToken).ConfigureAwait(false);

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var id = Guid.CreateVersion7(now);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Set<CandidateVerification>().Where(v => v.ExpiresAt < now.AddDays(-1)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        db.Add(new CandidateVerification
        {
            Id = id,
            EmailHash = emailHash,
            Purpose = purpose,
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
        if (send)
        {
            await emails.QueueAsync(new DirectEmail(email, RecruitmentNames.CodeEvent, null, caller.Language,
                new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["minutes"] = JsonSerializer.SerializeToElement(RecruitmentRules.CodeMinutes) },
                new Dictionary<string, string>(StringComparer.Ordinal) { ["code"] = code }), tx.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return CareersResult.Received;
    }

    // ------------------------------------------------------------------ apply

    public async Task<(CareersResult? Refusal, long MaxFileBytes, long MaxBodyBytes)> AdmitApplicationAsync(CareersCaller caller, string publicId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, CodeWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return (refused, 0, 0);
        }

        admitted = true;
        if (await PublicPostingAsync(publicId, cancellationToken).ConfigureAwait(false) is null)
        {
            return (CareersResult.NotFound, 0, 0);
        }

        var maxFile = (long)gate.Current!.UploadMaxMb * 1024 * 1024;
        return (null, maxFile, (MaxApplicationFiles * maxFile) + MaxApplicationData);
    }

    public async Task<CareersResult> ApplyAsync(CareersCaller caller, string publicId, ApplyData? data, IReadOnlyList<CareerFile> files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(files);
        if (!admitted && await gate.EnterAsync(caller.Address, CodeWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (data is null)
        {
            return CareersResult.Invalid("errors.data.invalid_request");
        }

        if (!string.IsNullOrEmpty(data.Website))
        {
            return CareersResult.Received;
        }

        var posting = await PublicPostingAsync(publicId, cancellationToken).ConfigureAwait(false);
        if (posting is null)
        {
            return CareersResult.NotFound;
        }

        if (!await FormTokenValidAsync(posting.PublicId, data.FormToken, cancellationToken).ConfigureAwait(false))
        {
            return CareersResult.Invalid(FormExpired);
        }

        var s = gate.Current!;
        if (data.ConsentProcess != true)
        {
            return CareersResult.Invalid(ConsentRequired);
        }

        if (!string.Equals(data.NoticeVersion, s.NoticeVersion, StringComparison.Ordinal))
        {
            return CareersResult.Invalid(NoticeChanged);
        }

        if (data.ConsentPool == true && s.PoolMonths <= 0)
        {
            return CareersResult.Invalid(PoolUnavailable);
        }

        var questions = await db.Set<PostingQuestion>().AsNoTracking().Where(q => q.PostingId == posting.Id).OrderBy(q => q.SortOrder).ToListAsync(cancellationToken).ConfigureAwait(false);
        var (form, errors) = Read(data, questions, files, s);
        if (errors.Count > 0)
        {
            return CareersResult.Invalid("errors.data.invalid_request", errors);
        }

        // 1. The code: a wrong one counts against it (and is refused before anything is stored).
        var emailHash = await keys.HashAsync(form!.Email, CareersKeys.EmailPurpose, cancellationToken).ConfigureAwait(false);
        var verification = await CheckCodeAsync(emailHash, RecruitmentCodes.PurposeApply, data.Code, cancellationToken).ConfigureAwait(false);
        if (verification is null)
        {
            return CareersResult.Invalid(CodeInvalid);
        }

        // 2. The files, stored and scanned before the application exists; an infected one stops it.
        var applicationId = Guid.CreateVersion7(clock.UtcNow);
        var stored = new List<(CareerFile File, AttachmentInfo Info)>();
        try
        {
            using (uploading.Begin(applicationId, posting.CompanyId))
            {
                foreach (var file in form.Files)
                {
                    var info = await uploader.UploadAsync(new AttachmentUpload(RecruitmentNames.ApplicationOwnerType, applicationId, file.FileName, file.Content,
                        file.Field == "resume" ? "resume" : "application_document", null, IsSensitive: true, ReplacesFileId: null), cancellationToken).ConfigureAwait(false);
                    stored.Add((file, info));
                    if (info.Status is FileStatuses.Quarantined or FileStatuses.Infected)
                    {
                        await DestroyAsync(stored, cancellationToken).ConfigureAwait(false);
                        return CareersResult.Invalid(FileRejected, new Dictionary<string, string[]> { [file.Field] = [FileRejected] });
                    }
                }
            }
        }
        catch (AttachmentUploadException ex)
        {
            await DestroyAsync(stored, cancellationToken).ConfigureAwait(false);
            return new CareersResult(ex.Status is 413 or 415 ? ex.Status : 400, Error: ex.ErrorKey);
        }

        // 3. Everything else in one transaction, with the code spent in it.
        CareersResult result;
        try
        {
            result = await StoreAsync(caller, posting, form, questions, s, emailHash, verification.Value, applicationId, stored, data.ConsentPool == true, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            db.ChangeTracker.Clear();
            await DestroyAsync(stored, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (result.Status >= 400)
        {
            db.ChangeTracker.Clear();
            await DestroyAsync(stored, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<CareersResult> StoreAsync(CareersCaller caller, JobPosting posting, ApplyForm form, List<PostingQuestion> questions, CareersSettings s, byte[] emailHash, Guid verificationId,
        Guid applicationId, List<(CareerFile File, AttachmentInfo Info)> stored, bool pool, CancellationToken ct)
    {
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (!await SpendCodeAsync(verificationId, ct).ConfigureAwait(false))
            {
                return CareersResult.Invalid(CodeInvalid);
            }

            await db.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({"candidate:" + Convert.ToHexString(emailHash)}, 0))", ct).ConfigureAwait(false);
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.job_postings where id = {posting.Id} for share", ct).ConfigureAwait(false);
            var current = await db.Set<JobPosting>().AsNoTracking().FirstAsync(p => p.Id == posting.Id, ct).ConfigureAwait(false);
            var now = clock.UtcNow;
            if (!RecruitmentRules.Accepting(current.Status, current.InternalOnly, current.PublicFrom, current.OpensAt, current.ClosesAt, now))
            {
                return CareersResult.NotFound;
            }

            var by = PublicRequestActor.SystemUserId;
            var enc = await encryptors.GetAsync(ct).ConfigureAwait(false);
            var candidate = await db.Set<Candidate>().FirstOrDefaultAsync(c => c.EmailHash == emailHash, ct).ConfigureAwait(false);
            if (candidate is null)
            {
                candidate = new Candidate { Id = Guid.CreateVersion7(now), EmailHash = emailHash, Source = RecruitmentCodes.SourceCareers, CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by, RowVersion = 1 };
                db.Add(candidate);
            }
            else
            {
                if (await db.Set<JobApplication>().AnyAsync(a => a.CandidateId == candidate.Id && a.PostingId == posting.Id, ct).ConfigureAwait(false))
                {
                    return new CareersResult(409, Error: AlreadyApplied);
                }

                EmploymentApplier.Bump(candidate, now, by);
            }

            candidate.FirstName = form.FirstName;
            candidate.LastName = form.LastName;
            candidate.Email = form.Email;
            candidate.Phone = form.Phone;
            candidate.PhoneHash = form.PhoneDigits is null ? null : await keys.HashAsync(form.PhoneDigits, CareersKeys.PhonePurpose, ct).ConfigureAwait(false);
            candidate.City = form.City;
            if (form.NationalIdNormal is { } normal)
            {
                candidate.NationalIdKind = form.NationalIdKind;
                candidate.NationalId = enc.Encrypt(Encoding.UTF8.GetBytes(form.NationalIdDisplay!), CandidateService.NationalIdPurpose);
                candidate.NationalIdHmac = await keys.HashAsync(form.NationalIdKind + ":" + normal, CareersKeys.NationalIdHashPurpose, ct).ConfigureAwait(false);
                candidate.NationalIdLast4 = normal.Length <= 4 ? normal : normal[^4..];
            }

            if (form.Profile is not null)
            {
                candidate.Profile = form.Profile;
            }

            candidate.LastAppliedAt = now;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            if (!await db.Set<CandidateAccount>().AnyAsync(a => a.CandidateId == candidate.Id, ct).ConfigureAwait(false))
            {
                db.Add(new CandidateAccount
                {
                    Id = Guid.CreateVersion7(now), CandidateId = candidate.Id, EmailVerifiedAt = now, FailedCount = 0, SessionEpoch = 1,
                    CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by, RowVersion = 1,
                });
            }

            var answers = new Dictionary<Guid, JsonElement>();
            foreach (var (questionId, value) in form.Answers)
            {
                answers[questionId] = value;
            }

            var rules = questions.Select(q => Rule(q)).ToList();
            var knockouts = RecruitmentRules.Knockouts(rules, answers);
            var requisition = await db.Set<Requisition>().AsNoTracking().FirstAsync(r => r.Id == posting.RequisitionId, ct).ConfigureAwait(false);
            db.Add(new JobApplication
            {
                Id = applicationId,
                CompanyId = posting.CompanyId,
                CandidateId = candidate.Id,
                PostingId = posting.Id,
                RequisitionId = posting.RequisitionId,
                OrgUnitId = posting.OrgUnitId,
                Source = RecruitmentCodes.SourceCareers,
                SubmittedAt = now,
                ReviewNeeded = knockouts.Count > 0,
                Knockout = knockouts.Count > 0 ? RecruitmentSupport.Doc(knockouts.Select(k => new { questionId = k.QuestionId, reason = k.Reason })) : null,
                RecruiterUserId = requisition.RecruiterUserId,
                Status = RecruitmentCodes.Active,
                CreatedAt = now,
                CreatedBy = by,
                UpdatedAt = now,
                UpdatedBy = by,
                RowVersion = 1,
            });
            // Part G12 (B52, R-3644): the recruiter is told; the posting's title, never the candidate.
            db.Add(RecruiterNotices.Event(RecruitmentNames.RecruiterApplicationEvent, "hrm.application", applicationId, now, posting.CompanyId, posting.Title, [requisition.RecruiterUserId], null));
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            foreach (var (questionId, value) in form.Answers)
            {
                db.Add(new ApplicationAnswer
                {
                    Id = Guid.CreateVersion7(now), ApplicationId = applicationId, CandidateId = candidate.Id, QuestionId = questionId, Value = JsonDocument.Parse(value.GetRawText()),
                    CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by, RowVersion = 1,
                });
            }

            foreach (var (file, info) in stored)
            {
                var questionFile = file.Field.StartsWith("file_", StringComparison.Ordinal) && Guid.TryParse(file.Field[5..], out var q) ? q : (Guid?)null;
                db.Add(new ApplicationFile
                {
                    Id = Guid.CreateVersion7(now), ApplicationId = applicationId, FileId = info.Id, Kind = questionFile is null ? "resume" : "answer",
                    CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by, RowVersion = 1,
                });
                if (questionFile is { } question)
                {
                    db.Add(new ApplicationAnswer
                    {
                        Id = Guid.CreateVersion7(now), ApplicationId = applicationId, CandidateId = candidate.Id, QuestionId = question, FileId = info.Id,
                        CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by, RowVersion = 1,
                    });
                }
            }

            db.Add(Consent(candidate.Id, RecruitmentCodes.ProcessConsent, RecruitmentCodes.Given, s.NoticeVersion, applicationId, now, null));
            if (pool)
            {
                db.Add(Consent(candidate.Id, RecruitmentCodes.PoolConsent, RecruitmentCodes.Given, s.NoticeVersion, applicationId, now, now.AddMonths(s.PoolMonths)));
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await emails.QueueAsync(new DirectEmail(form.Email, RecruitmentNames.ReceivedEvent, posting.CompanyId, caller.Language,
                new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["posting_title"] = JsonSerializer.SerializeToElement(posting.Title) }), tx.GetDbTransaction(), ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return CareersResult.Received;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
        {
            return pg.ConstraintName == "uq_applications_candidate_id_posting_id" ? new CareersResult(409, Error: AlreadyApplied) : new CareersResult(409, Error: Busy);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { ConstraintName: "ck_applications_rules" })
        {
            return CareersResult.NotFound;
        }
    }

    private async Task DestroyAsync(List<(CareerFile File, AttachmentInfo Info)> stored, CancellationToken ct)
    {
        if (stored.Count > 0)
        {
            await personalFiles.DestroyAsync([.. stored.Select(s => s.Info.Id)], "application not stored", PublicRequestActor.SystemUserId, ct).ConfigureAwait(false);
            stored.Clear();
        }
    }

    // ------------------------------------------------------------------ the candidate's own pages

    public async Task<CareersResult> SignInAsync(CareersCaller caller, SignInRequest request, CancellationToken cancellationToken)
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

        if (!await FormTokenValidAsync(AccountForm, request.FormToken, cancellationToken).ConfigureAwait(false))
        {
            return CareersResult.Invalid(FormExpired);
        }

        var email = RecruitmentRules.NormalizeEmail(request.Email);
        if (email is null)
        {
            return CareersResult.Invalid(CodeInvalid);
        }

        var emailHash = await keys.HashAsync(email, CareersKeys.EmailPurpose, cancellationToken).ConfigureAwait(false);
        var now = clock.UtcNow;

        // Review S1.66 M1: wrong codes are counted per address (its keyed hash), whether or not the address has an account, and the limit answers exactly as a wrong
        // code does; nothing is locked on the account and no open session ends, so neither the answers nor a lock tell anyone whether the address has applied.
        if (await gate.SignInFailuresAsync(emailHash, cancellationToken).ConfigureAwait(false) >= RecruitmentRules.SignInFailuresBeforeLock)
        {
            return CareersResult.Invalid(CodeInvalid);
        }

        var account = await (from a in db.Set<CandidateAccount>() join c in db.Set<Candidate>() on a.CandidateId equals c.Id where c.EmailHash == emailHash select a)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var verification = await CheckCodeAsync(emailHash, RecruitmentCodes.PurposeSignIn, request.Code, cancellationToken).ConfigureAwait(false);
        if (verification is null || account is null)
        {
            await gate.CountSignInFailureAsync(emailHash, cancellationToken).ConfigureAwait(false);
            return CareersResult.Invalid(CodeInvalid);
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await SpendCodeAsync(verification.Value, cancellationToken).ConfigureAwait(false))
        {
            return CareersResult.Invalid(CodeInvalid);
        }

        account.LastSignInAt = now;
        EmploymentApplier.Bump(account, now, PublicRequestActor.SystemUserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        var expires = now.AddMinutes(RecruitmentRules.SessionMinutes);
        return new CareersResult(200, new { session = await SessionAsync(account.CandidateId, account.SessionEpoch, expires, cancellationToken).ConfigureAwait(false), expiresAt = expires });
    }

    public async Task<CareersResult> MeAsync(CareersCaller caller, string? session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, ListWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var account = await AccountAsync(session, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new CareersResult(401, Error: SessionEnded);
        }

        var candidate = await db.Set<Candidate>().AsNoTracking().FirstAsync(c => c.Id == account.CandidateId, cancellationToken).ConfigureAwait(false);
        var applications = await (from a in db.Set<JobApplication>().AsNoTracking()
                                  join p in db.Set<JobPosting>().AsNoTracking() on a.PostingId equals p.Id
                                  where a.CandidateId == account.CandidateId
                                  orderby a.SubmittedAt descending
                                  select new { a.Id, p.Title, a.Status, a.SubmittedAt }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var pool = await PoolStateAsync(account.CandidateId, cancellationToken).ConfigureAwait(false);
        var reference = await ReferenceStateAsync(account.CandidateId, cancellationToken).ConfigureAwait(false);
        var s = gate.Current!;
        return new CareersResult(200, new
        {
            firstName = candidate.FirstName,
            referenceCheck = new { given = reference },
            applications = applications.Select(a => new
            {
                id = a.Id, postingTitle = a.Title, submittedAt = a.SubmittedAt, canWithdraw = a.Status == RecruitmentCodes.Active,
                status = a.Status switch { RecruitmentCodes.Active => "received", RecruitmentCodes.Rejected => "not_selected", _ => a.Status },
            }),
            talentPool = new { given = pool is not null, expiresAt = pool?.ExpiresAt, available = s.PoolMonths > 0, months = s.PoolMonths > 0 ? s.PoolMonths : (int?)null },
            noticeVersion = s.NoticeVersion,
            notice = Notice(s, caller.Language),
        });
    }

    public async Task<CareersResult> WithdrawAsync(CareersCaller caller, string? session, Guid applicationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, ListWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var account = await AccountAsync(session, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return new CareersResult(401, Error: SessionEnded);
        }

        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", cancellationToken).ConfigureAwait(false);
        var application = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == applicationId && a.CandidateId == account.CandidateId, cancellationToken).ConfigureAwait(false);
        if (application is null)
        {
            return CareersResult.NotFound; // another candidate's application is the same as none
        }

        if (application.Status != RecruitmentCodes.Active)
        {
            return new CareersResult(409, Error: RecruitmentErrors.NotActive);
        }

        var now = clock.UtcNow;
        application.Status = RecruitmentCodes.Withdrawn;
        application.WithdrawnAt = now;
        application.DispositionReason = "withdrawn_by_candidate";
        EmploymentApplier.Bump(application, now, PublicRequestActor.SystemUserId);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new CareersResult(200, new { id = application.Id, status = application.Status });
    }

    public async Task<CareersResult> ConsentAsync(CareersCaller caller, string? session, PoolConsentRequest request, CancellationToken cancellationToken)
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
        var pool = await PoolStateAsync(account.CandidateId, cancellationToken).ConfigureAwait(false);
        var last = await db.Set<CandidateConsent>().AsNoTracking().Where(c => c.CandidateId == account.CandidateId && c.Kind == RecruitmentCodes.PoolConsent)
            .MaxAsync(c => (DateTimeOffset?)c.GivenAt, cancellationToken).ConfigureAwait(false);
        if (last >= now)
        {
            now = last.Value.AddMilliseconds(1); // the newest record decides, so two acts in one instant still keep their order
        }

        if (request.Action == "give")
        {
            if (s.PoolMonths <= 0)
            {
                return CareersResult.Invalid(PoolUnavailable);
            }

            db.Add(Consent(account.CandidateId, RecruitmentCodes.PoolConsent, RecruitmentCodes.Given, s.NoticeVersion, null, now, now.AddMonths(s.PoolMonths)));
        }
        else if (pool is not null)
        {
            db.Add(Consent(account.CandidateId, RecruitmentCodes.PoolConsent, RecruitmentCodes.WithdrawnAction, s.NoticeVersion, null, now, null));
            await RemoveMembersAsync(account.CandidateId, now, cancellationToken).ConfigureAwait(false);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var after = await PoolStateAsync(account.CandidateId, cancellationToken).ConfigureAwait(false);
        return new CareersResult(200, new { given = after is not null, expiresAt = after?.ExpiresAt });
    }

    public async Task<CareersResult> SignOutAsync(CareersCaller caller, string? session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, ListWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var account = await AccountAsync(session, cancellationToken).ConfigureAwait(false);
        if (account is not null)
        {
            account.SessionEpoch++;
            EmploymentApplier.Bump(account, clock.UtcNow, PublicRequestActor.SystemUserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return new CareersResult(204);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The kind of job in the reader's words; a code no list knows (typed before the list was offered) is shown as it is.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(code))]
    private static string? TypeName(IReadOnlyList<Erp.Hrm.Application.People.CatalogueCode> types, string? code, string language) =>
        types.FirstOrDefault(t => t.Code == code)?.Name is { } names ? names.GetValueOrDefault(language) ?? names.GetValueOrDefault("en") ?? code : code;

    private IQueryable<JobPosting> Accepting(DateTimeOffset now) => db.Set<JobPosting>().AsNoTracking()
        .Where(p => p.Status == RecruitmentCodes.Published && (!p.InternalOnly || (p.PublicFrom != null && p.PublicFrom <= now)) && (p.OpensAt == null || p.OpensAt <= now) && (p.ClosesAt == null || p.ClosesAt > now));

    /// <summary>The posting of a public id when the careers page shows it; null for anything else (one answer for all).</summary>
    private async Task<JobPosting?> PublicPostingAsync(string? publicId, CancellationToken ct) =>
        RecruitmentRules.IsPublicId(publicId)
            ? await Accepting(clock.UtcNow).FirstOrDefaultAsync(p => p.PublicId == publicId, ct).ConfigureAwait(false)
            : null;

    private async Task<string> FormTokenAsync(string form, CancellationToken ct)
    {
        var issued = clock.UtcNow.ToUnixTimeSeconds();
        return RecruitmentRules.FormToken(issued, await keys.MacAsync(form + "|" + issued.ToString(CultureInfo.InvariantCulture), CareersKeys.FormPurpose, ct).ConfigureAwait(false));
    }

    private async Task<bool> FormTokenValidAsync(string form, string? token, CancellationToken ct)
    {
        if (RecruitmentRules.ReadFormToken(token) is not { } read)
        {
            return false;
        }

        return RecruitmentRules.FormTokenFresh(DateTimeOffset.FromUnixTimeSeconds(read.IssuedUnix), clock.UtcNow)
            && await keys.MacMatchesAsync(form + "|" + read.IssuedUnix.ToString(CultureInfo.InvariantCulture), CareersKeys.FormPurpose, read.Mac, ct).ConfigureAwait(false);
    }

    private async Task<string> SessionAsync(Guid candidateId, int epoch, DateTimeOffset expires, CancellationToken ct)
    {
        var exp = expires.ToUnixTimeSeconds();
        var mac = await keys.MacAsync(string.Create(CultureInfo.InvariantCulture, $"{candidateId:N}.{epoch}.{exp}"), CareersKeys.SessionPurpose, ct).ConfigureAwait(false);
        return RecruitmentRules.SessionToken(candidateId, epoch, exp, mac);
    }

    /// <summary>The account of a valid, unexpired session whose epoch is current and whose account is not locked; null otherwise.</summary>
    private async Task<CandidateAccount?> AccountAsync(string? session, CancellationToken ct)
    {
        if (RecruitmentRules.ReadSessionToken(session) is not { } t || DateTimeOffset.FromUnixTimeSeconds(t.ExpiresUnix) <= clock.UtcNow
            || !await keys.MacMatchesAsync(string.Create(CultureInfo.InvariantCulture, $"{t.CandidateId:N}.{t.Epoch}.{t.ExpiresUnix}"), CareersKeys.SessionPurpose, t.Mac, ct).ConfigureAwait(false))
        {
            return null;
        }

        var account = await db.Set<CandidateAccount>().FirstOrDefaultAsync(a => a.CandidateId == t.CandidateId, ct).ConfigureAwait(false);
        return account is null || account.SessionEpoch != t.Epoch ? null : account;
    }

    /// <summary>
    /// The newest unspent, unexpired code of the address and purpose when <paramref name="code"/> matches it. Every try first takes one of the code's attempts in
    /// one statement (review S1.66 L1: parallel guesses cannot exceed the limit, and none fails with a concurrency error); a code whose attempts are used up is never
    /// compared again. Null when there is no match.
    /// </summary>
    private async Task<Guid?> CheckCodeAsync(byte[] emailHash, string purpose, string? code, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var row = await db.Set<CandidateVerification>().AsNoTracking()
            .Where(v => v.EmailHash == emailHash && v.Purpose == purpose && v.ConsumedAt == null && v.ExpiresAt > now && v.Attempts < RecruitmentRules.CodeAttempts)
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

    /// <summary>Spends the code in the caller's transaction; false when another request spent it first.</summary>
    private async Task<bool> SpendCodeAsync(Guid verificationId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        return await db.Set<CandidateVerification>().Where(v => v.Id == verificationId && v.ConsumedAt == null && v.ExpiresAt > now)
            .ExecuteUpdateAsync(u => u.SetProperty(v => v.ConsumedAt, now).SetProperty(v => v.UpdatedAt, now).SetProperty(v => v.RowVersion, v => v.RowVersion + 1), ct).ConfigureAwait(false) == 1;
    }

    private async Task<CandidateConsent?> PoolStateAsync(Guid candidateId, CancellationToken ct)
    {
        var ring = await retention.GroupAsync(candidateId, ct).ConfigureAwait(false); // a candidate's merged rows count as one (R-936)
        var last = await db.Set<CandidateConsent>().AsNoTracking().Where(c => ring.Contains(c.CandidateId) && c.Kind == RecruitmentCodes.PoolConsent)
            .OrderByDescending(c => c.GivenAt).ThenByDescending(c => c.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return last is { Action: RecruitmentCodes.Given } && (last.ExpiresAt is null || last.ExpiresAt > clock.UtcNow) ? last : null;
    }

    private static CandidateConsent Consent(Guid candidate, string kind, string action, string version, Guid? application, DateTimeOffset now, DateTimeOffset? expires) => new()
    {
        Id = Guid.CreateVersion7(now),
        CandidateId = candidate,
        Kind = kind,
        Action = action,
        NoticeVersion = version,
        ApplicationId = application,
        GivenAt = now,
        ExpiresAt = expires,
        Channel = RecruitmentCodes.SourceCareers,
        CreatedAt = now,
        CreatedBy = PublicRequestActor.SystemUserId,
    };

    private static string Notice(CareersSettings s, string language) => language == "ur" && s.NoticeUr.Length > 0 ? s.NoticeUr : s.NoticeEn;

    private static string Summary(string description)
    {
        var text = RichText.PlainText(description);
        return text.Length <= 240 ? text : text[..240].TrimEnd() + "…";
    }

    private async Task<Dictionary<Guid, string>> NamesAsync(IEnumerable<Guid?> locations, IEnumerable<Guid?> units, string language, CancellationToken ct)
    {
        var names = new Dictionary<Guid, string>();
        foreach (var (kind, ids) in new[] { (OrgRecordKind.Location, locations), (OrgRecordKind.OrgUnit, units) })
        {
            var list = ids.Where(i => i is not null).Select(i => i!.Value).Distinct().ToList();
            if (list.Count == 0)
            {
                continue;
            }

            foreach (var record in await org.FindAsync(kind, list, ct).ConfigureAwait(false))
            {
                names[record.Id] = record.Name.TryGetValue(language, out var n) && !string.IsNullOrEmpty(n) ? n : record.Name.TryGetValue("en", out var en) ? en : record.Code;
            }
        }

        return names;
    }

    private static string? Name(Dictionary<Guid, string> names, Guid? id) => id is { } k && names.TryGetValue(k, out var n) ? n : null;

    private static QuestionRule Rule(PostingQuestion q) => new(
        q.Id,
        q.Kind,
        q.Required,
        q.Options is null ? [] : [.. q.Options.RootElement.EnumerateArray().Select(o => o.GetProperty("code").GetString() ?? string.Empty)],
        q.Knockout?.RootElement);

    private sealed record ApplyForm(
        string FirstName, string LastName, string Email, string? Phone, string? PhoneDigits, string? City, string? NationalIdKind, string? NationalIdNormal, string? NationalIdDisplay,
        JsonDocument? Profile, List<(Guid QuestionId, JsonElement Value)> Answers, List<CareerFile> Files);

    /// <summary>Checks the form against the posting's questions and the careers settings; field name to error key.</summary>
    private static (ApplyForm? Form, Dictionary<string, string[]> Errors) Read(ApplyData data, List<PostingQuestion> questions, IReadOnlyList<CareerFile> files, CareersSettings s)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var first = RecruitmentRules.Name(data.FirstName);
        var last = RecruitmentRules.Name(data.LastName);
        var email = RecruitmentRules.NormalizeEmail(data.Email);
        if (first is null)
        {
            errors["firstName"] = [RecruitmentErrors.Required];
        }

        if (last is null)
        {
            errors["lastName"] = [RecruitmentErrors.Required];
        }

        if (email is null)
        {
            errors["email"] = [RecruitmentErrors.Invalid];
        }

        string? phone = null;
        string? digits = null;
        if (!string.IsNullOrWhiteSpace(data.Phone))
        {
            digits = RecruitmentRules.PhoneDigits(data.Phone);
            if (digits is null)
            {
                errors["phone"] = [RecruitmentErrors.Invalid];
            }
            else
            {
                phone = data.Phone.Trim();
            }
        }

        var city = data.City?.Trim();
        if (city is { Length: > 100 } || (city ?? string.Empty).Any(char.IsControl))
        {
            errors["city"] = [RecruitmentErrors.Invalid];
        }

        string? kind = null;
        string? normal = null;
        string? display = null;
        if (!string.IsNullOrWhiteSpace(data.NationalId))
        {
            kind = data.NationalIdKind;
            display = data.NationalId.Trim();
            normal = new string([.. display.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit)]);
            if (kind is null || !s.NationalIdKinds.Contains(kind, StringComparer.Ordinal) || normal.Length is < 4 or > 40 || display.Length > 60)
            {
                errors["nationalId"] = [RecruitmentErrors.Invalid];
            }
        }

        JsonDocument? profile = null;
        if (data.Profile is { } p)
        {
            var lists = new[] { p.Education ?? [], p.Experience ?? [], p.Skills ?? [] };
            if (lists.Any(l => l.Count > ProfileItems || l.Any(i => string.IsNullOrWhiteSpace(i) || i.Length > ProfileItemLength || i.Any(char.IsControl))))
            {
                errors["profile"] = [RecruitmentErrors.Invalid];
            }
            else
            {
                profile = RecruitmentSupport.Doc(new { education = lists[0].Select(i => i.Trim()), experience = lists[1].Select(i => i.Trim()), skills = lists[2].Select(i => i.Trim()) });
            }
        }

        var given = data.Answers ?? new Dictionary<string, JsonElement>();
        if (given.Count > questions.Count || given.Keys.Any(k => !Guid.TryParse(k, out var id) || questions.All(q => q.Id != id)))
        {
            errors["answers"] = [RecruitmentErrors.Invalid];
        }

        var answers = new List<(Guid, JsonElement)>();
        var maxBytes = (long)s.UploadMaxMb * 1024 * 1024;
        var accepted = new List<CareerFile>();
        foreach (var file in files)
        {
            var field = file.Field;
            var known = field == "resume" || (field.StartsWith("file_", StringComparison.Ordinal) && Guid.TryParse(field[5..], out var qid) && questions.Any(q => q.Id == qid && q.Kind == "file"));
            if (!known || files.Count(f => f.Field == field) > 1)
            {
                errors[field.Length <= 60 ? field : "files"] = [RecruitmentErrors.Invalid];
                continue;
            }

            if (file.Content.LongLength > maxBytes)
            {
                errors[field] = [FileTooLarge];
                continue;
            }

            if (!ResumeFiles.Acceptable(file.FileName, file.Content))
            {
                errors[field] = [FileType];
                continue;
            }

            accepted.Add(file with { FileName = ResumeFiles.SafeName(file.FileName) });
        }

        if (accepted.All(f => f.Field != "resume") && !errors.ContainsKey("resume"))
        {
            errors["resume"] = [RecruitmentErrors.Required];
        }

        foreach (var q in questions)
        {
            if (q.Kind == "file")
            {
                if (q.Required && accepted.All(f => f.Field != "file_" + q.Id) && !errors.ContainsKey("file_" + q.Id))
                {
                    errors["file_" + q.Id] = [RecruitmentErrors.Required];
                }

                continue;
            }

            var key = given.Keys.FirstOrDefault(k => Guid.TryParse(k, out var id) && id == q.Id);
            var (value, error) = RecruitmentRules.Answer(Rule(q), key is null ? null : given[key]);
            if (error is not null)
            {
                errors["answers." + q.Id] = [error == "required" ? RecruitmentErrors.Required : error == "too_long" ? RecruitmentErrors.TooLong : RecruitmentErrors.Invalid];
            }
            else if (value is { } v)
            {
                answers.Add((q.Id, v));
            }
        }

        return errors.Count > 0
            ? (null, errors)
            : (new ApplyForm(first!, last!, email!, phone, digits, string.IsNullOrEmpty(city) ? null : city, kind, normal, display, profile, answers, accepted), errors);
    }
}
