using System.Security.Cryptography;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Jobs;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Retention and erasure of candidate data (slice S1.66 Build item 20; BR-12; FR-HRM-REC-04). A candidate not hired is anonymised once every application's posting has been closed for
/// the retention period (setting <c>hrm.rec.retention_days_after_close</c>, never fewer than the 30-day floor of the privacy notice, <see cref="OfferRules.RetentionDate"/>), unless a
/// talent-pool consent of theirs is in force (a candidate's merged rows count as one). Anonymising replaces the names, contacts, sealed identifier, profile, answers, parsed
/// suggestions, interview links, scorecard comments, assessment summaries, check contacts and results and the offers' personal text with erased values, destroys the files, removes the
/// pool memberships, deletes the sign-in, then destroys the candidate's audit key so the change log's values read as erased. Consents, stage history and the scores are kept (a
/// consent record is the proof; the history and scores name no one once the candidate is anonymous). A candidate who was hired, or whose offer is open or accepted and not yet hired,
/// is never erased here (the person is an employee's record now); a file under legal hold stops the erasure of its candidate. Every change goes through the HR context, so the change log
/// records it; the transaction setting <c>erp.candidate_erasure</c> lets the database rules of scorecards and offers accept the clearing of free text and nothing else.
/// </summary>
internal sealed class CandidateRetention(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    ISettings settings,
    IPersonalFiles files,
    ISubjectAuditKeys auditKeys,
    IOutboundErasure outbound) : ICandidateRetention
{
    public const string Erased = "Erased";
    public const string Hired = "errors.hrm.candidate.hired";
    public const string OfferOpen = "errors.hrm.candidate.offer_open";
    public const string LegalHold = "errors.hrm.candidate.legal_hold";
    public const string AlreadyErased = "errors.hrm.candidate.already_erased";
    private const int Batch = 200;
    private const int RepairDays = 90;
    private static readonly string[] LiveOffers = [OfferCodes.Pending, OfferCodes.Approved, OfferCodes.Sent, OfferCodes.Accepted];

    public async Task<RetentionOutcome> RunAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var days = Int((await settings.GetAsync(HrmSettingKeys.HrmRecRetentionDaysAfterClose, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value);
        var (candidates, destroyed, held) = (0, 0, 0);
        var due = await DueAsync(now, days, cancellationToken).ConfigureAwait(false);
        foreach (var id in due)
        {
            var result = await AnonymiseAsync(id, "retention", actor.UserId, cancellationToken).ConfigureAwait(false);
            if (result.Refusal is { } refusal)
            {
                if (refusal == LegalHold)
                {
                    held += result.FilesHeld;
                }

                continue;
            }

            candidates++;
            destroyed += result.FilesDestroyed;
        }

        var removed = await RemoveEndedMembersAsync(now, cancellationToken).ConfigureAwait(false);
        await RepairAuditKeysAsync(now, cancellationToken).ConfigureAwait(false);
        return new RetentionOutcome(candidates, destroyed, held, removed, due.Count);
    }

    public async Task<PeopleResult> EraseAsync(Guid candidateId, string reason, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesErase, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var text = string.IsNullOrWhiteSpace(reason) ? "erasure_request" : reason.Trim();
        if (text.Length > OfferRules.ReasonLength)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [RecruitmentErrors.TooLong] });
        }

        // An erasure ends every application of the person, so the right is needed for each of them (S1.84c, R-2600); a person with an application elsewhere is erased by somebody who holds it there too.
        var applications = db.Set<JobApplication>().AsNoTracking().Where(a => a.CandidateId == candidateId);
        var all = await applications.CountAsync(cancellationToken).ConfigureAwait(false);
        var covered = await (await scope.HeldForAsync(applications, RecruitmentPermissions.CandidatesErase, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false))
            .CountAsync(cancellationToken).ConfigureAwait(false);
        if (covered < all)
        {
            return covered == 0 ? PeopleResult.NotFound : PeopleResult.Forbidden();
        }

        // Nobody erases somebody who applied for the same posting as they did, or themselves (R-3959). The person's own erasure on the careers page and the nightly job do not come here.
        if (await OwnApplications.RefusalForCandidateAsync(db, candidateId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var result = await AnonymiseAsync(candidateId, "erasure: " + text, actor.UserId, cancellationToken).ConfigureAwait(false);
        return result.Refusal is { } refusal
            ? (refusal == "errors.data.not_found" ? PeopleResult.NotFound : PeopleResult.Conflict(refusal))
            : new PeopleResult(PeopleOutcome.Done, Body: new { candidateId, erased = true, filesDestroyed = result.FilesDestroyed });
    }

    /// <summary>The candidates due for anonymisation now: nobody hired, no live offer, no talent-pool consent in force, every application's retention date passed.</summary>
    internal async Task<List<Guid>> DueAsync(DateTimeOffset now, int configuredDays, CancellationToken ct)
    {
        var rows = await (from a in db.Set<JobApplication>().AsNoTracking()
                          join p in db.Set<JobPosting>().AsNoTracking() on a.PostingId equals p.Id
                          join c in db.Set<Candidate>().AsNoTracking() on a.CandidateId equals c.Id
                          where c.AnonymisedAt == null
                          select new
                          {
                              a.CandidateId, a.Status, a.WithdrawnAt,
                              PostingClosed = p.ClosedAt ?? (p.Status == RecruitmentCodes.Closed ? p.ClosesAt : null),
                              NeverCloses = p.ClosedAt == null && p.Status != RecruitmentCodes.Closed && p.ClosesAt == null,
                              Ended = db.Set<ApplicationStageHistory>().Where(h => h.ApplicationId == a.Id && (h.Kind == PipelineCodes.Reject || h.Kind == PipelineCodes.AutoReject || h.Kind == PipelineCodes.Withdraw)).Max(h => (DateTimeOffset?)h.At),
                              a.UpdatedAt,
                          }).ToListAsync(ct).ConfigureAwait(false);
        // The exclusions (a talent-pool consent in force, a hire or a live offer, a file on legal hold) are applied before the batch is cut, so that candidates who cannot be erased never
        // use up the batch and starve the others (review S1.66c H2). The oldest retention dates go first.
        var ready = new List<(Guid Id, DateTimeOffset Due)>();
        foreach (var group in rows.GroupBy(r => r.CandidateId))
        {
            // A rejected or withdrawn application on a posting that never closes is due by its own end (review S1.66c L9); one on a posting that will still close waits for the close.
            if (group.Any(r => r.Status is RecruitmentCodes.Active or OfferCodes.Offered or OfferCodes.Hired || (r.PostingClosed is null && !r.NeverCloses)))
            {
                continue;
            }

            var dates = group.Select(r => r.PostingClosed is { } closed
                ? OfferRules.RetentionDate(closed, r.WithdrawnAt, configuredDays)
                : OfferRules.RetentionDateOfEnded(r.WithdrawnAt ?? r.Ended ?? r.UpdatedAt, configuredDays)).ToList();
            if (now < dates.Max())
            {
                continue;
            }

            ready.Add((group.Key, dates.Max()));
        }

        var due = new List<Guid>();
        foreach (var (id, _) in ready.OrderBy(r => r.Due).ThenBy(r => r.Id))
        {
            if (await PoolInForceAsync(id, now, ct).ConfigureAwait(false) || await HiredOrLiveAsync(id, ct).ConfigureAwait(false) || await HeldFilesAsync(id, ct).ConfigureAwait(false))
            {
                continue;
            }

            due.Add(id);
            if (due.Count >= Batch)
            {
                break;
            }
        }

        return due;
    }

    /// <summary>True when any file of the candidate's applications, assessments, checks or offers is on legal hold (the erasure would refuse it).</summary>
    private async Task<bool> HeldFilesAsync(Guid candidateId, CancellationToken ct)
    {
        var group = await GroupAsync(candidateId, ct).ConfigureAwait(false);
        var applicationIds = await db.Set<JobApplication>().AsNoTracking().Where(a => group.Contains(a.CandidateId)).Select(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
        var assessmentIds = await db.Set<Assessment>().AsNoTracking().Where(a => applicationIds.Contains(a.ApplicationId)).Select(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
        var checkIds = await db.Set<ReferenceCheck>().AsNoTracking().Where(c => applicationIds.Contains(c.ApplicationId)).Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
        var offerIds = await db.Set<Offer>().AsNoTracking().Where(o => group.Contains(o.CandidateId)).Select(o => o.Id).ToListAsync(ct).ConfigureAwait(false);
        var fileIds = await db.Set<ApplicationFile>().AsNoTracking().Where(f => applicationIds.Contains(f.ApplicationId)).Select(f => f.FileId).ToListAsync(ct).ConfigureAwait(false);
        fileIds.AddRange(await db.Set<ApplicationAnswer>().AsNoTracking().Where(a => applicationIds.Contains(a.ApplicationId) && a.FileId != null).Select(a => a.FileId!.Value).ToListAsync(ct).ConfigureAwait(false));
        var stored = await files.ListAsync(applicationIds.Concat(assessmentIds).Concat(checkIds).Concat(offerIds).ToList(), fileIds, ct).ConfigureAwait(false);
        return stored.Any(f => f.LegalHold);
    }

    /// <summary>The candidate's own rows and every row merged into them, as one subject (R-936).</summary>
    internal async Task<List<Guid>> GroupAsync(Guid candidateId, CancellationToken ct)
    {
        var root = candidateId;
        for (var i = 0; i < 10; i++)
        {
            var next = await db.Set<Candidate>().AsNoTracking().Where(c => c.Id == root).Select(c => c.MergedIntoId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (next is null)
            {
                break;
            }

            root = next.Value;
        }

        var group = new List<Guid> { root };
        for (var i = 0; i < group.Count && group.Count < 50; i++)
        {
            var current = group[i];
            group.AddRange(await db.Set<Candidate>().AsNoTracking().Where(c => c.MergedIntoId == current).Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false));
        }

        return group;
    }

    /// <summary>
    /// The groups of many candidates at once (the same rule as <see cref="GroupAsync"/>, a handful of queries instead of a few per candidate): each id maps to its group, the kept candidate
    /// first. Used where a list is checked (pool reads and the retention job's removal of ended memberships).
    /// </summary>
    internal async Task<Dictionary<Guid, List<Guid>>> GroupsOfAsync(IReadOnlyCollection<Guid> candidateIds, CancellationToken ct)
    {
        var pointer = candidateIds.Distinct().ToDictionary(i => i, i => i);
        for (var round = 0; round < 10 && pointer.Count > 0; round++)
        {
            var ids = pointer.Values.Distinct().ToList();
            var parents = await db.Set<Candidate>().AsNoTracking().Where(c => ids.Contains(c.Id) && c.MergedIntoId != null).ToDictionaryAsync(c => c.Id, c => c.MergedIntoId!.Value, ct).ConfigureAwait(false);
            if (parents.Count == 0)
            {
                break;
            }

            foreach (var key in pointer.Keys.ToList())
            {
                if (parents.TryGetValue(pointer[key], out var parent))
                {
                    pointer[key] = parent;
                }
            }
        }

        var roots = pointer.Values.Distinct().ToList();
        var groups = roots.ToDictionary(r => r, r => new List<Guid> { r });
        var rootOf = roots.ToDictionary(r => r, r => r);
        var frontier = roots;
        for (var round = 0; round < 5 && frontier.Count > 0; round++)
        {
            var children = await db.Set<Candidate>().AsNoTracking().Where(c => c.MergedIntoId != null && frontier.Contains(c.MergedIntoId.Value)).Select(c => new { c.Id, Parent = c.MergedIntoId!.Value }).ToListAsync(ct).ConfigureAwait(false);
            foreach (var child in children.Where(c => rootOf.ContainsKey(c.Parent) && !rootOf.ContainsKey(c.Id)))
            {
                rootOf[child.Id] = rootOf[child.Parent];
                groups[rootOf[child.Id]].Add(child.Id);
            }

            frontier = [.. children.Select(c => c.Id)];
        }

        return pointer.ToDictionary(p => p.Key, p => groups[p.Value]);
    }

    /// <summary>The newest talent-pool record of each group, and whether it is a given one that has not run out, for every group of <paramref name="groups"/> in one query.</summary>
    internal async Task<Dictionary<Guid, bool>> PoolsInForceAsync(IReadOnlyCollection<List<Guid>> groups, DateTimeOffset now, CancellationToken ct)
    {
        var all = groups.SelectMany(g => g).Distinct().ToList();
        var consents = await db.Set<CandidateConsent>().AsNoTracking().Where(c => all.Contains(c.CandidateId) && c.Kind == RecruitmentCodes.PoolConsent)
            .Select(c => new { c.Id, c.CandidateId, c.Action, c.GivenAt, c.ExpiresAt }).ToListAsync(ct).ConfigureAwait(false);
        var byCandidate = consents.ToLookup(c => c.CandidateId);
        var result = new Dictionary<Guid, bool>();
        foreach (var group in groups)
        {
            var last = group.SelectMany(id => byCandidate[id]).OrderByDescending(c => c.GivenAt).ThenByDescending(c => c.Id).FirstOrDefault();
            result[group[0]] = last is { Action: RecruitmentCodes.Given } && (last.ExpiresAt is null || last.ExpiresAt > now);
        }

        return result;
    }

    /// <summary>Whether a talent-pool consent of the candidate (or a row merged with them) is in force: the newest record is a given one that has not run out.</summary>
    internal async Task<bool> PoolInForceAsync(Guid candidateId, DateTimeOffset now, CancellationToken ct)
    {
        var group = await GroupAsync(candidateId, ct).ConfigureAwait(false);
        var last = await db.Set<CandidateConsent>().AsNoTracking().Where(c => group.Contains(c.CandidateId) && c.Kind == RecruitmentCodes.PoolConsent)
            .OrderByDescending(c => c.GivenAt).ThenByDescending(c => c.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return last is { Action: RecruitmentCodes.Given } && (last.ExpiresAt is null || last.ExpiresAt > now);
    }

    private async Task<bool> HiredOrLiveAsync(Guid candidateId, CancellationToken ct)
    {
        var group = await GroupAsync(candidateId, ct).ConfigureAwait(false);
        return await db.Set<JobApplication>().AsNoTracking().AnyAsync(a => group.Contains(a.CandidateId) && a.Status == OfferCodes.Hired, ct).ConfigureAwait(false)
            || await db.Set<Offer>().AsNoTracking().AnyAsync(o => group.Contains(o.CandidateId) && (LiveOffers.Contains(o.Status) || o.EmploymentId != null), ct).ConfigureAwait(false);
    }

    /// <summary>Anonymises one candidate (and the rows merged into them). Refusal is an error key; the files are destroyed first, the audit key last.</summary>
    internal async Task<(string? Refusal, int FilesDestroyed, int FilesHeld)> AnonymiseAsync(Guid candidateId, string reason, Guid actorId, CancellationToken ct)
    {
        var candidate = await db.Set<Candidate>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == candidateId, ct).ConfigureAwait(false);
        if (candidate is null)
        {
            return ("errors.data.not_found", 0, 0);
        }

        if (candidate.AnonymisedAt is not null)
        {
            return (AlreadyErased, 0, 0);
        }

        var group = await GroupAsync(candidateId, ct).ConfigureAwait(false);
        if (await db.Set<JobApplication>().AsNoTracking().AnyAsync(a => group.Contains(a.CandidateId) && a.Status == OfferCodes.Hired, ct).ConfigureAwait(false)
            || await db.Set<Offer>().AsNoTracking().AnyAsync(o => group.Contains(o.CandidateId) && o.EmploymentId != null, ct).ConfigureAwait(false))
        {
            return (Hired, 0, 0);
        }

        if (await db.Set<Offer>().AsNoTracking().AnyAsync(o => group.Contains(o.CandidateId) && LiveOffers.Contains(o.Status), ct).ConfigureAwait(false))
        {
            return (OfferOpen, 0, 0);
        }

        var applicationIds = await db.Set<JobApplication>().AsNoTracking().Where(a => group.Contains(a.CandidateId)).Select(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
        var assessmentIds = await db.Set<Assessment>().AsNoTracking().Where(a => applicationIds.Contains(a.ApplicationId)).Select(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
        var checkIds = await db.Set<ReferenceCheck>().AsNoTracking().Where(c => applicationIds.Contains(c.ApplicationId)).Select(c => c.Id).ToListAsync(ct).ConfigureAwait(false);
        var offerIds = await db.Set<Offer>().AsNoTracking().Where(o => group.Contains(o.CandidateId)).Select(o => o.Id).ToListAsync(ct).ConfigureAwait(false);
        var fileIds = await db.Set<ApplicationFile>().AsNoTracking().Where(f => applicationIds.Contains(f.ApplicationId)).Select(f => f.FileId).ToListAsync(ct).ConfigureAwait(false);
        fileIds.AddRange(await db.Set<ApplicationAnswer>().AsNoTracking().Where(a => applicationIds.Contains(a.ApplicationId) && a.FileId != null).Select(a => a.FileId!.Value).ToListAsync(ct).ConfigureAwait(false));
        var owners = applicationIds.Concat(assessmentIds).Concat(checkIds).Concat(offerIds).ToList();
        var stored = await files.ListAsync(owners, fileIds, ct).ConfigureAwait(false);
        var held = stored.Count(f => f.LegalHold);
        if (held > 0)
        {
            return (LegalHold, 0, held);
        }

        var destroyed = stored.Count == 0 ? [] : await files.DestroyAsync([.. stored.Select(f => f.Id)], reason, actorId, ct).ConfigureAwait(false);

        var now = clock.UtcNow;
        var oldAddresses = new List<string>();
        await using (var tx = await HrmTransactions.BeginAsync(db, ct).ConfigureAwait(false))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select set_config('erp.candidate_erasure', 'on', true)", ct).ConfigureAwait(false);
            var oldHashes = new List<byte[]>();
            foreach (var row in await db.Set<Candidate>().Where(c => group.Contains(c.Id)).ToListAsync(ct).ConfigureAwait(false))
            {
                oldHashes.Add(row.EmailHash);
                if (!string.IsNullOrWhiteSpace(row.Email))
                {
                    oldAddresses.Add(row.Email);
                }

                row.FirstName = Erased;
                row.LastName = Erased;
                row.Email = "erased-" + row.Id.ToString("N") + "@erased.invalid";
                row.EmailHash = RandomNumberGenerator.GetBytes(32);
                row.Phone = null;
                row.PhoneHash = null;
                row.City = null;
                row.NationalIdKind = null;
                row.NationalId = null;
                row.NationalIdHmac = null;
                row.NationalIdLast4 = null;
                row.Profile = null;
                row.AnonymisedAt = now;
                EmploymentApplier.Bump(row, now, actorId);
            }

            await db.Set<CandidateVerification>().Where(v => oldHashes.Contains(v.EmailHash)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            foreach (var account in await db.Set<CandidateAccount>().Where(a => group.Contains(a.CandidateId)).ToListAsync(ct).ConfigureAwait(false))
            {
                db.Remove(account);
            }

            foreach (var application in await db.Set<JobApplication>().Where(a => applicationIds.Contains(a.Id)).ToListAsync(ct).ConfigureAwait(false))
            {
                if (application.Status == RecruitmentCodes.Active)
                {
                    // An erased candidate's open applications end with the erasure (review S1.66c L8, R-1321): nobody works an "Erased" application through the pipeline.
                    application.Status = RecruitmentCodes.Withdrawn;
                    application.WithdrawnAt = now;
                    db.Add(new ApplicationStageHistory
                    {
                        Id = Guid.CreateVersion7(now),
                        ApplicationId = application.Id,
                        FromStageId = application.StageId,
                        Kind = PipelineCodes.Withdraw,
                        ReasonCode = "erasure",
                        At = now,
                        CreatedAt = now,
                        CreatedBy = actorId,
                    });
                }

                application.Parsed = null;
                application.Knockout = null;
                application.DispositionReason = null;
                EmploymentApplier.Bump(application, now, actorId);
            }

            // What was typed about a move goes; the move, its kind and its reason code stay (R-1186 as amended by R-3346; rule hrm.tg_application_stage_history_erasure).
            await db.Set<ApplicationStageHistory>().Where(h => applicationIds.Contains(h.ApplicationId) && h.Reason != null)
                .ExecuteUpdateAsync(u => u.SetProperty(h => h.Reason, (string?)null), ct).ConfigureAwait(false);

            foreach (var answer in await db.Set<ApplicationAnswer>().Where(a => applicationIds.Contains(a.ApplicationId)).ToListAsync(ct).ConfigureAwait(false))
            {
                answer.Value = null;
                answer.FileId = null;
                EmploymentApplier.Bump(answer, now, actorId);
            }

            foreach (var interview in await db.Set<Interview>().Where(i => applicationIds.Contains(i.ApplicationId)).ToListAsync(ct).ConfigureAwait(false))
            {
                interview.Link = null;
                interview.Location = null;
                interview.ChangeReason = null;
                EmploymentApplier.Bump(interview, now, actorId);
            }

            var cards = await db.Set<Scorecard>().Where(c => applicationIds.Contains(c.ApplicationId)).ToListAsync(ct).ConfigureAwait(false);
            var cardIds = cards.Select(c => c.Id).ToList();
            foreach (var card in cards.Where(c => c.Comment is not null))
            {
                card.Comment = null;
                EmploymentApplier.Bump(card, now, actorId);
            }

            foreach (var score in await db.Set<ScorecardScore>().Where(s => cardIds.Contains(s.ScorecardId) && s.Comment != null).ToListAsync(ct).ConfigureAwait(false))
            {
                score.Comment = null;
                EmploymentApplier.Bump(score, now, actorId);
            }

            foreach (var assessment in await db.Set<Assessment>().Where(a => applicationIds.Contains(a.ApplicationId)).ToListAsync(ct).ConfigureAwait(false))
            {
                assessment.Summary = null;
                EmploymentApplier.Bump(assessment, now, actorId);
            }

            foreach (var check in await db.Set<ReferenceCheck>().Where(c => applicationIds.Contains(c.ApplicationId)).ToListAsync(ct).ConfigureAwait(false))
            {
                check.SubjectContact = null;
                check.ResultSummary = null;
                EmploymentApplier.Bump(check, now, actorId);
            }

            foreach (var offer in await db.Set<Offer>().Where(o => offerIds.Contains(o.Id)).ToListAsync(ct).ConfigureAwait(false))
            {
                offer.TermsText = null;
                offer.DeclineReason = null;
                offer.EndReason = null;
                offer.Evidence = null;
                offer.DocumentFileId = null;
                EmploymentApplier.Bump(offer, now, actorId);
            }

            foreach (var member in await db.Set<TalentPoolMember>().Where(m => group.Contains(m.CandidateId) && m.RemovedAt == null).ToListAsync(ct).ConfigureAwait(false))
            {
                member.RemovedAt = now;
                member.RemovedReason = "erased";
                member.Note = null;
                EmploymentApplier.Bump(member, now, actorId);
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }

        // The address leaves the outbound queue and the notification log too (review S1.66c M1, R-702).
        await outbound.EraseRecipientsAsync(oldAddresses, "erased-" + candidateId.ToString("N") + "@erased.invalid", ct, "hrm.candidate.").ConfigureAwait(false);
        foreach (var id in group)
        {
            await auditKeys.DestroyAsync(id, reason, ct).ConfigureAwait(false);
        }

        return (null, destroyed.Count, 0);
    }

    /// <summary>
    /// Destroys the audit key of candidates anonymised in the last 90 days whose key is still live: the erasure destroys it after its commit, and a failure there would otherwise never be tried
    /// again (review S1.66c L10, R-1322). Destroying a key is idempotent; the security event is written only when a key is destroyed.
    /// </summary>
    internal async Task<int> RepairAuditKeysAsync(DateTimeOffset now, CancellationToken ct)
    {
        var since = now.AddDays(-RepairDays);
        var ids = await db.Set<Candidate>().AsNoTracking().Where(c => c.AnonymisedAt != null && c.AnonymisedAt >= since).OrderBy(c => c.AnonymisedAt).Select(c => c.Id).Take(2000).ToListAsync(ct).ConfigureAwait(false);
        var repaired = 0;
        foreach (var id in await auditKeys.LiveAsync(ids, ct).ConfigureAwait(false))
        {
            if (await auditKeys.DestroyAsync(id, "retention_repair", ct).ConfigureAwait(false))
            {
                repaired++;
            }
        }

        return repaired;
    }

    /// <summary>Removes the members whose consent has run out or was withdrawn (the careers page removes them at the moment of withdrawal; this catches expiry).</summary>
    internal async Task<int> RemoveEndedMembersAsync(DateTimeOffset now, CancellationToken ct)
    {
        var removed = 0;
        while (true)
        {
            var members = await db.Set<TalentPoolMember>().Where(m => m.RemovedAt == null).OrderBy(m => m.Id).Take(2000).ToListAsync(ct).ConfigureAwait(false);
            if (members.Count == 0)
            {
                return removed;
            }

            var groups = await GroupsOfAsync([.. members.Select(m => m.CandidateId)], ct).ConfigureAwait(false);
            var inForce = await PoolsInForceAsync([.. groups.Values.DistinctBy(g => g[0])], now, ct).ConfigureAwait(false);
            var ended = members.Where(m => !inForce[groups[m.CandidateId][0]]).ToList();
            foreach (var member in ended)
            {
                member.RemovedAt = now;
                member.RemovedReason = "consent_ended";
                EmploymentApplier.Bump(member, now, actor.UserId);
            }

            if (ended.Count == 0)
            {
                return removed; // the oldest 2000 members are all in force: the rest are looked at on a later run
            }

            removed += ended.Count;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (members.Count < 2000)
            {
                return removed;
            }
        }
    }

    private static int Int(System.Text.Json.JsonElement v) => v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}

/// <summary>The job <c>hrm.rec_retention</c> (slice S1.66 Build item 20; BR-12): daily, anonymises candidates past retention without a talent-pool consent in force.</summary>
internal sealed class CandidateRetentionJob : IJobHandler
{
    public string Code => RecruitmentNames.RetentionJob;

    public async Task RunAsync(IJobExecution job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var outcome = await job.Services.GetRequiredService<ICandidateRetention>().RunAsync(cancellationToken).ConfigureAwait(false);
        await job.LogAsync("info", $"{outcome.Due} candidates due, {outcome.Candidates} candidates anonymised, {outcome.FilesDestroyed} files destroyed, {outcome.FilesHeld} files on legal hold, {outcome.MembersRemoved} pool members removed.", cancellationToken).ConfigureAwait(false);
    }
}
