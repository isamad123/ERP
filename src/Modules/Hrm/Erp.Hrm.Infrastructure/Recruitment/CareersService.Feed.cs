using Erp.Hrm.Application.Recruitment;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Recruitment;

// The feed of the published postings for a job board (slice S1.66d item 24; slice S1.66 finding 10): the same postings the careers page lists (published, public, inside their dates), made by
// the file-feed adapter. The text goes out sanitised like the page's; nothing about a candidate, an application or a requisition is read.
internal sealed partial class CareersService
{
    private const int FeedMost = 500;

    public async Task<CareersResult> FeedAsync(CareersCaller caller, string? format, string baseAddress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (await gate.EnterAsync(caller.Address, ListWeight, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var chosen = string.IsNullOrEmpty(format) ? "json" : format.ToLowerInvariant();
        if (!publisher.Formats.Contains(chosen, StringComparer.Ordinal))
        {
            return CareersResult.Invalid("errors.data.invalid_request");
        }

        var rows = await Accepting(clock.UtcNow).OrderByDescending(p => p.PublishedAt).ThenBy(p => p.Id).Take(FeedMost).ToListAsync(cancellationToken).ConfigureAwait(false);
        var names = await NamesAsync(rows.Select(r => r.LocationId), rows.Select(r => (Guid?)r.OrgUnitId), "en", cancellationToken).ConfigureAwait(false);
        var postings = rows.Select(p => new JobBoardPosting(
            p.PublicId, p.Title, RichText.Sanitize(p.Description), Name(names, p.LocationId), Name(names, p.OrgUnitId), p.EmploymentType, p.Language,
            PostingAudience.Since(p.PublishedAt, p.PublicFrom) ?? p.CreatedAt, p.ClosesAt, baseAddress.TrimEnd('/') + "/careers/" + p.PublicId)).ToList();
        return new CareersResult(200, publisher.Build(postings, chosen), Cacheable: true);
    }
}
