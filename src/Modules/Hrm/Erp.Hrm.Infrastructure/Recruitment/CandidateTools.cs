using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Recruitment;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Access;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// Resume suggestions and duplicate candidates (slice S1.66b item 10; FR-HRM-REC-04). Parsing reads the application's resume only once its malware scan passed (the kernel
/// serves it only then) and only on a recruiter's request; what it finds is kept on the application as suggestions and changes nothing of the candidate until the recruiter
/// confirms named fields (R-935). An identifier suggestion is kept sealed with the customer's key like one a candidate typed. Duplicates are advice: the candidates in the
/// caller's view who share a phone or an identifier; merging is held for a second person with a preview, moves the applications, and never touches a consent row (R-936).
/// </summary>
internal sealed class CandidateTools(
    HrmDbContext db,
    IClock clock,
    ICurrentActor actor,
    IPermissionChecker permissions,
    IDataScopeFilter scope,
    IFieldAccess fields,
    ISensitiveAccessLog accessLog,
    IFieldEncryptorProvider encryptors,
    ISettings settings,
    IRecordFiles files,
    IAttachmentReader reader,
    IResumeParser parser,
    IHeldChanges held,
    CareersKeys keys) : ICandidateTools
{
    private DbContextScopeSource Source => new(db);

    // ------------------------------------------------------------------ parsing

    public async Task<PeopleResult> ParseAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsManage, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", cancellationToken).ConfigureAwait(false);
            var application = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
            if (application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.CandidatesRead, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            var resumeIds = await db.Set<ApplicationFile>().AsNoTracking().Where(f => f.ApplicationId == applicationId && f.Kind == "resume").Select(f => f.FileId).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (resumeIds.Count == 0)
            {
                return PeopleResult.Conflict(PipelineErrors.ParseNoResume);
            }

            var stored = await files.CurrentDetailsAsync(RecruitmentNames.ApplicationOwnerType, applicationId, null, cancellationToken).ConfigureAwait(false);
            var resume = stored.FirstOrDefault(f => resumeIds.Contains(f.Id));
            if (resume is null || resume.Status != FileStatuses.Clean)
            {
                return PeopleResult.Conflict(PipelineErrors.ParseNotReady); // only a file whose scan passed is ever read
            }

            var content = await reader.ReadAsync(resume.Id, cancellationToken).ConfigureAwait(false);
            var patterns = await IdPatternsAsync(application.CompanyId, cancellationToken).ConfigureAwait(false);
            var parsed = await parser.ParseAsync(content.FileName, content.Content, patterns, cancellationToken).ConfigureAwait(false);
            var now = clock.UtcNow;
            var enc = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
            var entries = new JsonArray();
            foreach (var s in parsed.Suggestions)
            {
                var entry = new JsonObject { ["field"] = s.Field, ["status"] = "suggested" };
                if (s.Field == "nationalId")
                {
                    var display = s.Values[0].Trim();
                    var normal = Normal(display);
                    entry["kind"] = s.Kind;
                    entry["last4"] = normal.Length <= 4 ? normal : normal[^4..];
                    entry["sealed"] = Convert.ToBase64String(enc.Encrypt(Encoding.UTF8.GetBytes(display), CandidateService.NationalIdPurpose));
                }
                else
                {
                    entry["values"] = new JsonArray([.. s.Values.Select(v => (JsonNode)JsonValue.Create(v)!)]);
                }

                entries.Add(entry);
            }

            application.Parsed = RecruitmentSupport.Doc(new JsonObject { ["parser"] = parsed.Parser, ["parsedAt"] = now, ["textFound"] = parsed.TextFound, ["fields"] = entries });
            EmploymentApplier.Bump(application, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await accessLog.RecordAsync(CandidateAccess.Fields.Resource, application.CandidateId, ["profile", "phone", "national_id_last4"], "view", 1, cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: ParsedJson(application));
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PeopleResult> ConfirmParsedAsync(Guid applicationId, ParsedConfirm confirm, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.ApplicationsManage, cancellationToken).ConfigureAwait(false)
            || !await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var wanted = confirm.Fields?.Distinct(StringComparer.Ordinal).ToList() ?? [];
        if (wanted.Count == 0 || wanted.Any(f => f is not ("phone" or "nationalId" or "education" or "experience" or "skills")) || confirm.RowVersion is null)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["fields"] = [RecruitmentErrors.Invalid] });
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"select 1 from hrm.applications where id = {applicationId} for update", cancellationToken).ConfigureAwait(false);
            var application = await db.Set<JobApplication>().FirstOrDefaultAsync(a => a.Id == applicationId, cancellationToken).ConfigureAwait(false);
            if (application is null || !await scope.WorksOnAsync(application, RecruitmentPermissions.CandidatesRead, Source, cancellationToken).ConfigureAwait(false))
            {
                return PeopleResult.NotFound;
            }

            if (await OwnApplications.RefusalAsync(db, application.PostingId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
            {
                return applied;
            }

            if (application.RowVersion != confirm.RowVersion)
            {
                return PeopleResult.Conflict(PersonServiceKeys.Concurrency);
            }

            if (application.Parsed is null || JsonNode.Parse(application.Parsed.RootElement.GetRawText()) is not JsonObject parsed || parsed["fields"] is not JsonArray entries)
            {
                return PeopleResult.Conflict(PipelineErrors.ParseNothing);
            }

            var candidate = await db.Set<Candidate>().FirstAsync(c => c.Id == application.CandidateId, cancellationToken).ConfigureAwait(false);
            var profile = candidate.Profile is null ? new JsonObject() : JsonNode.Parse(candidate.Profile.RootElement.GetRawText())!.AsObject();
            var now = clock.UtcNow;
            var taken = 0;
            foreach (var name in wanted)
            {
                var entry = entries.OfType<JsonObject>().FirstOrDefault(e => (string?)e["field"] == name && (string?)e["status"] == "suggested");
                if (entry is null)
                {
                    continue;
                }

                switch (name)
                {
                    case "phone":
                        var phone = (string?)(entry["values"] as JsonArray)?[0];
                        var digits = RecruitmentRules.PhoneDigits(phone);
                        if (phone is null || digits is null)
                        {
                            continue;
                        }

                        candidate.Phone = phone;
                        candidate.PhoneHash = await keys.HashAsync(digits, CareersKeys.PhonePurpose, cancellationToken).ConfigureAwait(false);
                        break;
                    case "nationalId":
                        var kind = (string?)entry["kind"];
                        var sealedValue = (string?)entry["sealed"];
                        var allowed = (await settings.GetAsync(HrmSettingKeys.HrmRecNationalIdKinds, new SettingContext(application.CompanyId, null), cancellationToken).ConfigureAwait(false)).Value;
                        if (kind is null || sealedValue is null || allowed.ValueKind != JsonValueKind.Array || !allowed.EnumerateArray().Any(k => k.ValueKind == JsonValueKind.String && k.GetString() == kind))
                        {
                            return PeopleResult.Fields(new Dictionary<string, string[]> { ["fields"] = [RecruitmentErrors.Invalid] });
                        }

                        var enc = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
                        var normal = Normal(Encoding.UTF8.GetString(enc.Decrypt(Convert.FromBase64String(sealedValue), CandidateService.NationalIdPurpose)));
                        candidate.NationalIdKind = kind;
                        candidate.NationalId = Convert.FromBase64String(sealedValue);
                        candidate.NationalIdHmac = await keys.HashAsync(kind + ":" + normal, CareersKeys.NationalIdHashPurpose, cancellationToken).ConfigureAwait(false);
                        candidate.NationalIdLast4 = normal.Length <= 4 ? normal : normal[^4..];
                        break;
                    default:
                        profile[name] = entry["values"]?.DeepClone() ?? new JsonArray();
                        break;
                }

                entry["status"] = "confirmed";
                entry["confirmedAt"] = now;
                taken++;
            }

            if (taken == 0)
            {
                return PeopleResult.Conflict(PipelineErrors.ParseNothing);
            }

            candidate.Profile = JsonDocument.Parse(profile.ToJsonString());
            EmploymentApplier.Bump(candidate, now, actor.UserId);
            application.Parsed = JsonDocument.Parse(parsed.ToJsonString());
            EmploymentApplier.Bump(application, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Done, Body: ParsedJson(application));
        }, null, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ duplicates and merging

    public async Task<PeopleResult> DuplicatesAsync(Guid candidateId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesRead, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var inView = await ApplicationsInViewAsync(cancellationToken).ConfigureAwait(false);
        var candidate = await db.Set<Candidate>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == candidateId && c.MergedIntoId == null, cancellationToken).ConfigureAwait(false);
        if (candidate is null || !await inView.AnyAsync(a => a.CandidateId == candidateId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalForCandidateAsync(db, candidateId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var own = await OwnApplications.PostingsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        var phone = candidate.PhoneHash;
        var identifier = candidate.NationalIdHmac;
        var others = await db.Set<Candidate>().AsNoTracking()
            .Where(c => c.Id != candidateId && c.MergedIntoId == null && c.AnonymisedAt == null
                && ((phone != null && c.PhoneHash == phone) || (identifier != null && c.NationalIdHmac == identifier)))
            .Where(c => inView.Any(a => a.CandidateId == c.Id) && !inView.Any(a => a.CandidateId == c.Id && own.Contains(a.PostingId))).Take(20).ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = new List<JsonObject>();
        foreach (var other in others)
        {
            var reasons = new JsonArray();
            if (phone is not null && other.PhoneHash is { } p && p.AsSpan().SequenceEqual(phone))
            {
                reasons.Add("phone");
            }

            if (identifier is not null && other.NationalIdHmac is { } n && n.AsSpan().SequenceEqual(identifier))
            {
                reasons.Add("national_id");
            }

            var shaped = await ShapeNamesAsync(other, cancellationToken).ConfigureAwait(false);
            items.Add(new JsonObject
            {
                ["candidateId"] = other.Id,
                ["reasons"] = reasons,
                ["candidate"] = shaped,
                ["applications"] = await inView.CountAsync(a => a.CandidateId == other.Id, cancellationToken).ConfigureAwait(false),
            });
        }

        return new PeopleResult(PeopleOutcome.Done, Body: new { candidateId, items });
    }

    public async Task<PeopleResult> MergePreviewAsync(Guid sourceId, Guid targetId, CancellationToken cancellationToken)
    {
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesMerge, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (sourceId != targetId && !await MayMergeAsync(sourceId, targetId, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalForCandidateAsync(db, sourceId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        if (await OwnApplications.RefusalForCandidateAsync(db, targetId, actor.UserId, cancellationToken).ConfigureAwait(false) is { } also)
        {
            return also;
        }

        var problem = await MergePlanner.PreviewAsync(db, scope, sourceId, targetId, cancellationToken).ConfigureAwait(false);
        return problem.Refusal is { } refusal
            ? refusal
            : new PeopleResult(PeopleOutcome.Done, Body: new
            {
                sourceId,
                targetId,
                applicationsToMove = problem.Plan!.Moves.Count,
                conflicts = problem.Plan.Conflicts,
                consentsKept = problem.Plan.Consents,
                source = await ShapeNamesAsync(problem.Plan.Source, cancellationToken).ConfigureAwait(false),
                target = await ShapeNamesAsync(problem.Plan.Target, cancellationToken).ConfigureAwait(false),
            });
    }

    public async Task<PeopleResult> RequestMergeAsync(MergeWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await permissions.HasPermissionAsync(RecruitmentPermissions.CandidatesMerge, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var reason = write.Reason?.Trim();
        if (write.SourceId is not { } source || write.TargetId is not { } target || string.IsNullOrEmpty(reason) || reason.Length > 500)
        {
            return PeopleResult.Fields(new Dictionary<string, string[]> { ["reason"] = [string.IsNullOrEmpty(reason) ? RecruitmentErrors.Required : RecruitmentErrors.TooLong] });
        }

        if (source != target && !await MayMergeAsync(source, target, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await OwnApplications.RefusalForCandidateAsync(db, source, actor.UserId, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        if (await OwnApplications.RefusalForCandidateAsync(db, target, actor.UserId, cancellationToken).ConfigureAwait(false) is { } also)
        {
            return also;
        }

        var plan = await MergePlanner.PreviewAsync(db, scope, source, target, cancellationToken).ConfigureAwait(false);
        if (plan.Refusal is { } refusal)
        {
            return refusal;
        }

        return await RecruitmentSupport.InTransactionAsync(db, async () =>
        {
            var payload = JsonSerializer.Serialize(new { sourceId = source, targetId = target }, JsonSerializerOptions.Web);
            var id = await held.SubmitAsync(new HeldChangeRequest(RecruitmentNames.MergeKind, "hrm.candidates", source, payload, reason), db.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken).ConfigureAwait(false);
            return new PeopleResult(PeopleOutcome.Pending, Body: new { requestId = id, sourceId = source, targetId = target });
        }, null, cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<IQueryable<JobApplication>> ApplicationsInViewAsync(CancellationToken ct) =>
        await scope.ApplyActionAsync(db.Set<JobApplication>().AsNoTracking(), ApplicationAccess.Scope, RecruitmentPermissions.CandidatesRead, Source, ct).ConfigureAwait(false);

    /// <summary>The caller may merge both candidates: the right counts for applications of its own company (S1.84c, R-2600).</summary>
    private async Task<bool> MayMergeAsync(Guid sourceId, Guid targetId, CancellationToken ct)
    {
        var mine = await scope.HeldForAsync(db.Set<JobApplication>().AsNoTracking(), RecruitmentPermissions.CandidatesMerge, Source, ct).ConfigureAwait(false);
        return await mine.AnyAsync(a => a.CandidateId == sourceId, ct).ConfigureAwait(false) && await mine.AnyAsync(a => a.CandidateId == targetId, ct).ConfigureAwait(false);
    }

    private async Task<JsonObject?> ShapeNamesAsync(Candidate candidate, CancellationToken ct)
    {
        var inView = await ApplicationsInViewAsync(ct).ConfigureAwait(false);
        var application = await inView.Where(a => a.CandidateId == candidate.Id).OrderByDescending(a => a.SubmittedAt).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (application is null)
        {
            return null;
        }

        var plan = await fields.PlanAsync(CandidateAccess.Fields, ApplicationAccess.Scope, "read", Source, ct).ConfigureAwait(false);
        var access = (await plan.ResolveAsync([application], Source, ct).ConfigureAwait(false))[0];
        var shaped = FieldShaping.Shape(new JsonObject { ["id"] = candidate.Id, ["firstName"] = candidate.FirstName, ["lastName"] = candidate.LastName, ["email"] = candidate.Email }, CandidateAccess.Fields, access);
        var shown = FieldShaping.SensitiveShown([shaped], CandidateAccess.Fields, [access]);
        if (shown.Count > 0)
        {
            await accessLog.RecordAsync(CandidateAccess.Fields.Resource, candidate.Id, shown, "view", 1, ct).ConfigureAwait(false);
        }

        return shaped;
    }

    private async Task<IReadOnlyList<string>> IdPatternsAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmRecParseIdPatterns, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)] : [];
    }

    private static string Normal(string display) => new([.. display.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit)]);

    private static JsonObject ParsedJson(JobApplication a)
    {
        var node = a.Parsed is null ? new JsonObject() : JsonNode.Parse(a.Parsed.RootElement.GetRawText())!.AsObject();
        if (node["fields"] is JsonArray entries)
        {
            foreach (var e in entries.OfType<JsonObject>())
            {
                e.Remove("sealed"); // the sealed identifier never leaves the server
            }
        }

        node["applicationId"] = a.Id;
        node["rowVersion"] = a.RowVersion;
        return node;
    }
}

/// <summary>What a merge would move (see <see cref="MergePlanner"/>).</summary>
internal sealed record MergePlan(Candidate Source, Candidate Target, IReadOnlyList<JobApplication> Moves, IReadOnlyList<string> Conflicts, int Consents);

/// <summary>The checks and the plan of merging one candidate into another, shared by the request, its preview and the approval's handler.</summary>
internal static class MergePlanner
{
    /// <summary>The plan, or the refusal: both candidates exist, are different, are not merged or anonymised, the caller sees both and no posting has an application from both.</summary>
    public static async Task<(MergePlan? Plan, PeopleResult? Refusal)> PreviewAsync(HrmDbContext db, IDataScopeFilter scope, Guid sourceId, Guid targetId, CancellationToken ct)
    {
        if (sourceId == targetId)
        {
            return (null, PeopleResult.Conflict(PipelineErrors.MergeSame));
        }

        var source = await db.Set<Candidate>().FirstOrDefaultAsync(c => c.Id == sourceId, ct).ConfigureAwait(false);
        var target = await db.Set<Candidate>().FirstOrDefaultAsync(c => c.Id == targetId, ct).ConfigureAwait(false);
        var src = new DbContextScopeSource(db);
        var visible = await scope.ApplyAsync(db.Set<JobApplication>().AsNoTracking(), ApplicationAccess.Scope, "manage", src, ct).ConfigureAwait(false);
        if (source is null || target is null || !await visible.AnyAsync(a => a.CandidateId == sourceId, ct).ConfigureAwait(false) || !await visible.AnyAsync(a => a.CandidateId == targetId, ct).ConfigureAwait(false))
        {
            return (null, PeopleResult.NotFound);
        }

        if (source.MergedIntoId is not null || target.MergedIntoId is not null || source.AnonymisedAt is not null || target.AnonymisedAt is not null)
        {
            return (null, PeopleResult.Conflict(PipelineErrors.MergeDone));
        }

        var moves = await db.Set<JobApplication>().Where(a => a.CandidateId == sourceId).ToListAsync(ct).ConfigureAwait(false);
        var targetPostings = await db.Set<JobApplication>().AsNoTracking().Where(a => a.CandidateId == targetId).Select(a => a.PostingId).ToListAsync(ct).ConfigureAwait(false);
        var conflicts = moves.Where(m => targetPostings.Contains(m.PostingId)).Select(m => m.PostingId.ToString()).ToList();
        if (conflicts.Count > 0)
        {
            return (null, PeopleResult.Conflict(PipelineErrors.MergeConflict, new Dictionary<string, object?> { ["postings"] = conflicts }));
        }

        var consents = await db.Set<CandidateConsent>().AsNoTracking().CountAsync(c => c.CandidateId == sourceId, ct).ConfigureAwait(false);
        return (new MergePlan(source, target, moves, conflicts, consents), null);
    }

    /// <summary>
    /// Applies the merge in the caller's transaction (tracked, the caller saves): the applications, their answers and checks move to the target, the source is marked merged
    /// and its sessions end. Consent rows are not touched: they stay with the candidate who gave them (R-936).
    /// </summary>
    public static async Task ApplyAsync(HrmDbContext db, MergePlan plan, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"select set_config('erp.candidate_merge', 'on', true)", ct).ConfigureAwait(false);
        var ids = plan.Moves.Select(m => m.Id).ToList();
        foreach (var application in plan.Moves)
        {
            application.CandidateId = plan.Target.Id;
            EmploymentApplier.Bump(application, now, by);
        }

        foreach (var answer in await db.Set<ApplicationAnswer>().Where(a => ids.Contains(a.ApplicationId)).ToListAsync(ct).ConfigureAwait(false))
        {
            answer.CandidateId = plan.Target.Id;
            EmploymentApplier.Bump(answer, now, by);
        }

        foreach (var check in await db.Set<ReferenceCheck>().Where(c => ids.Contains(c.ApplicationId)).ToListAsync(ct).ConfigureAwait(false))
        {
            check.CandidateId = plan.Target.Id;
            EmploymentApplier.Bump(check, now, by);
        }

        plan.Source.MergedIntoId = plan.Target.Id;
        plan.Source.MergedAt = now;
        EmploymentApplier.Bump(plan.Source, now, by);
        if (plan.Moves.Count > 0)
        {
            plan.Target.LastAppliedAt = plan.Moves.Max(m => m.SubmittedAt) is var latest && (plan.Target.LastAppliedAt is null || latest > plan.Target.LastAppliedAt) ? latest : plan.Target.LastAppliedAt;
            EmploymentApplier.Bump(plan.Target, now, by);
        }

        var account = await db.Set<CandidateAccount>().FirstOrDefaultAsync(a => a.CandidateId == plan.Source.Id, ct).ConfigureAwait(false);
        if (account is not null)
        {
            account.SessionEpoch++; // the source candidate's open sessions end
            EmploymentApplier.Bump(account, now, by);
        }
    }
}

/// <summary>
/// The approval of a held candidate merge (kind <c>hrm.candidate.merge</c>, slice S1.66b R-936): a second person with the merge approval permission, who must see both
/// candidates in their own data scope, applies it in the approval's transaction; the person who asked never approves it (the kernel's rule, FR-XM-32),
/// and nobody approves or rejects one of a candidate who applied for a posting they applied for themselves (R-3959).
/// </summary>
internal sealed class CandidateMergeHandler(IServiceProvider services, IDataScopeFilter scope, IClock clock, ICurrentActor actor) : IHeldChangeHandler
{
    public string Kind => RecruitmentNames.MergeKind;

    public string ApprovePermission => RecruitmentPermissions.CandidatesMergeApprove;

    public async Task<bool> VisibleAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } payload)
        {
            return false;
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        if ((await MergePlanner.PreviewAsync(db, scope, payload.SourceId, payload.TargetId, cancellationToken).ConfigureAwait(false)).Refusal is { Outcome: PeopleOutcome.NotFound })
        {
            return false;
        }

        // The right to approve counts for applications of its own company only (S1.84b, R-2288).
        var mine = await scope.ApplyActionAsync(db.Set<JobApplication>().AsNoTracking(), ApplicationAccess.Scope, ApprovePermission, new DbContextScopeSource(db), cancellationToken).ConfigureAwait(false);
        return await mine.AnyAsync(a => a.CandidateId == payload.SourceId, cancellationToken).ConfigureAwait(false) && await mine.AnyAsync(a => a.CandidateId == payload.TargetId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<HeldChangeProblem?> CheckAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } payload)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        return (await MergePlanner.PreviewAsync(db, scope, payload.SourceId, payload.TargetId, cancellationToken).ConfigureAwait(false)).Refusal is { } refusal ? new HeldChangeProblem(refusal.Error ?? "errors.data.rejected") : null;
    }

    public async Task<HeldChangeProblem?> ApplyAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } payload)
        {
            return new HeldChangeProblem("errors.data.invalid_request");
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (await OwnPostingAsync(db, payload, cancellationToken).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        var (plan, refusal) = await MergePlanner.PreviewAsync(db, scope, payload.SourceId, payload.TargetId, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return new HeldChangeProblem(refusal.Error ?? "errors.data.rejected");
        }

        await MergePlanner.ApplyAsync(db, plan!, clock.UtcNow, change.RequestedBy, cancellationToken).ConfigureAwait(false);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new HeldChangeProblem(PersonServiceKeys.Concurrency);
        }

        return null;
    }

    public async Task<HeldChangeProblem?> CheckRejectAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } payload)
        {
            return null; // what cannot be read may always be refused
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        return await OwnPostingAsync(db, payload, cancellationToken).ConfigureAwait(false);
    }

    private async Task<HeldChangeProblem?> OwnPostingAsync(HrmDbContext db, MergePayload payload, CancellationToken ct) =>
        await OwnApplications.RefusalForCandidateAsync(db, payload.SourceId, actor.UserId, ct).ConfigureAwait(false) is not null
        || await OwnApplications.RefusalForCandidateAsync(db, payload.TargetId, actor.UserId, ct).ConfigureAwait(false) is not null
            ? new HeldChangeProblem(RecruitmentErrors.OwnPosting, Forbidden: true) : null;

    public async Task<HeldChangeDescription> DescribeAsync(HeldChange change, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (Read(change) is not { } payload)
        {
            return new HeldChangeDescription(null, []);
        }

        await using var db = await OnAsync(transaction, cancellationToken).ConfigureAwait(false);
        var moves = await db.Set<JobApplication>().AsNoTracking().CountAsync(a => a.CandidateId == payload.SourceId, cancellationToken).ConfigureAwait(false);
        string Short(Guid id) => id.ToString("N")[^8..];
        static Dictionary<string, string> Names(string en, string ur) => new(StringComparer.Ordinal) { ["en"] = en, ["ur"] = ur };
        var count = moves.ToString(CultureInfo.InvariantCulture);
        return new HeldChangeDescription(
            Names("Candidate " + Short(payload.SourceId), "امیدوار " + Short(payload.SourceId)),
            [new HeldChangeDetail("changes.detail.mergeInto", "names", Names: Names($"candidate {Short(payload.TargetId)} ({count} applications move)", $"امیدوار {Short(payload.TargetId)} ({count} درخواستیں منتقل ہوں گی)"))]);
    }

    private async Task<HrmDbContext> OnAsync(DbTransaction transaction, CancellationToken ct)
    {
        var db = new HrmDbContext(services.GetRequiredService<DbContextOptions<HrmDbContext>>());
        db.Database.SetDbConnection(transaction.Connection, contextOwnsConnection: false);
        await db.Database.UseTransactionAsync(transaction, ct).ConfigureAwait(false);
        return db;
    }

    private static MergePayload? Read(HeldChange change)
    {
        try
        {
            return JsonSerializer.Deserialize<MergePayload>(change.Payload, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record MergePayload(Guid SourceId, Guid TargetId);
}
