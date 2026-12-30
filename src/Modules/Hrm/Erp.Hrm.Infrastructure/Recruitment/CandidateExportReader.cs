using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Infrastructure.Persistence;
using Erp.Hrm.Application.Generated;
using Erp.Hrm.Contracts.Recruitment;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Itg;
using Microsoft.EntityFrameworkCore;
using JobApplication = Erp.Hrm.Domain.Generated.Application;

namespace Erp.Hrm.Infrastructure.Recruitment;

/// <summary>
/// The candidates' list for the export centre (slice S1.66d item 24; FR-ADM-DAT-04): one row per application in the caller's view with the candidate's name and contacts, shaped by the
/// candidate field plan of that very application (review S1.66 M3, R-611: a field the role hides is left out, a masked one is masked), under the usual export rules of the centre (watermark,
/// approval while the customer's setting asks for it, every export logged). The list never carries the national identifier, a score or a comment. The filter takes <c>companyId</c>,
/// <c>postingId</c> and <c>status</c>; the cursor is the row offset.
/// </summary>
internal sealed class CandidateExportReader(HrmDbContext db, ICurrentActor actor, IDataScopeFilter scope, IFieldAccess fields) : IExportRowReader
{
    public const string ListCode = "hrm.recruitment_candidates";
    private static readonly string[] Keys = ["applicationId", "postingTitle", "status", "source", "submittedAt", "firstName", "lastName", "email", "phone", "city"];
    private static readonly string[] Personal = ["firstName", "lastName", "email", "phone", "city"];

    public string Code => ListCode;

    public string ReadPermission => RecruitmentPermissions.CandidatesRead;

    /// <summary>No pay in it (R-2626).</summary>
    public bool HoldsPay => false;

    /// <summary>The filter knows <c>companyId</c> (S1.74d4, R-2570).</summary>
    public bool LimitsToCompany => true;

    public Task<IReadOnlyList<(ExportColumn Column, string Access)>> ColumnsAsync(Guid? companyId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<(ExportColumn, string)>>([.. Keys.Select(k => (new ExportColumn(k, k, Personal.Contains(k) ? "personal" : null, false), "visible"))]);

    public async Task<ExportPage> ReadPageAsync(ExportQuery query, string? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var source = new DbContextScopeSource(db);
        var own = await OwnApplications.PostingsAsync(db, actor.UserId, cancellationToken).ConfigureAwait(false);
        var rows = db.Set<JobApplication>().AsNoTracking().Where(a => !own.Contains(a.PostingId)); // as the lists (R-3959)
        if (query.Filter.ValueKind == JsonValueKind.Object)
        {
            if (query.Filter.TryGetProperty("companyId", out var company) && company.TryGetGuid(out var companyId))
            {
                rows = rows.Where(a => a.CompanyId == companyId);
            }

            if (query.Filter.TryGetProperty("postingId", out var posting) && posting.TryGetGuid(out var postingId))
            {
                rows = rows.Where(a => a.PostingId == postingId);
            }

            if (query.Filter.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String && status.GetString() is { Length: > 0 } statusText)
            {
                rows = rows.Where(a => a.Status == statusText);
            }
        }

        var scoped = await scope.ApplyActionAsync(rows, ApplicationAccess.Scope, RecruitmentPermissions.CandidatesRead, source, cancellationToken).ConfigureAwait(false);
        var offset = int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : 0;
        var take = Math.Clamp(limit, 1, 500);
        var page = await (from a in scoped
                          join c in db.Set<Candidate>().AsNoTracking() on a.CandidateId equals c.Id
                          join p in db.Set<JobPosting>().AsNoTracking() on a.PostingId equals p.Id
                          where c.AnonymisedAt == null
                          orderby a.SubmittedAt descending, a.Id
                          select new { App = a, c.FirstName, c.LastName, c.Email, c.Phone, c.City, PostingTitle = p.Title }).Skip(offset).Take(take + 1).ToListAsync(cancellationToken).ConfigureAwait(false);
        var more = page.Count > take;
        if (more)
        {
            page.RemoveAt(page.Count - 1);
        }

        var plan = await fields.PlanAsync(CandidateAccess.Fields, ApplicationAccess.Scope, "read", source, cancellationToken).ConfigureAwait(false);
        var maps = await plan.ResolveAsync([.. page.Select(x => x.App)], source, cancellationToken).ConfigureAwait(false);
        var shaped = new List<JsonObject>();
        for (var i = 0; i < page.Count; i++)
        {
            var x = page[i];
            var person = FieldShaping.Shape(new JsonObject { ["firstName"] = x.FirstName, ["lastName"] = x.LastName, ["email"] = x.Email, ["phone"] = x.Phone, ["city"] = x.City }, CandidateAccess.Fields, maps[i]);
            var row = new JsonObject
            {
                ["applicationId"] = x.App.Id, ["postingTitle"] = x.PostingTitle, ["status"] = x.App.Status, ["source"] = x.App.Source, ["submittedAt"] = x.App.SubmittedAt,
            };
            foreach (var key in Personal)
            {
                row[key] = person[key]?.DeepClone();
            }

            shaped.Add(row);
        }

        return new ExportPage(shaped, more ? (offset + take).ToString(CultureInfo.InvariantCulture) : null, FieldShaping.SensitiveShown(shaped, CandidateAccess.Fields, maps));
    }
}
