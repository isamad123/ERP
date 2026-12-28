using Erp.Hrm.Application.People;
using Erp.Hrm.Application.Relations;
using Erp.Hrm.Contracts.Relations;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Erp.Hrm.Infrastructure.Relations.Assets;

internal sealed partial class AssetService
{
    private const int MaxBookingHours = 24 * 14;
    private const int CalendarWindowDays = 14;
    private const int MaxCalendarWindowDays = 62;

    public async Task<PeopleResult> ResourcesAsync(Guid? companyId, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Book, cancellationToken).ConfigureAwait(false) && !await StaffAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (await CompanyAsync(companyId, cancellationToken, Booking).ConfigureAwait(false) is not { } company)
        {
            return Done(Array.Empty<object>());
        }

        var rows = await db.Set<Resource>().AsNoTracking().Where(r => r.CompanyId == company && r.Status == "active").OrderBy(r => r.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(r => new { r.Id, r.CompanyId, r.AssetTypeId, r.Code, Name = Names(r.NameI18n), r.LocationId, r.Status }));
    }

    public async Task<PeopleResult> CreateResourceAsync(ResourceWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        if (Code(write.Code) is not { } code)
        {
            return PeopleResult.Invalid(CodeInvalid);
        }

        if (!NameOk(write.Name))
        {
            return PeopleResult.Invalid(NameInvalid);
        }

        if (await CompanyAsync(write.CompanyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false) is not { } company)
        {
            return PeopleResult.NotFound;
        }

        var type = write.AssetTypeId is { } tid ? await db.Set<AssetType>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid && t.CompanyId == company && t.Status == "active" && t.Kind == "resource", cancellationToken).ConfigureAwait(false) : null;
        if (type is null)
        {
            return PeopleResult.Invalid(TypeInvalid);
        }

        if (await db.Set<Resource>().AnyAsync(r => r.CompanyId == company && r.Code == code, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(CodeInvalid);
        }

        var now = Now();
        var row = new Resource
        {
            Id = Guid.CreateVersion7(now), CompanyId = company, AssetTypeId = type.Id, Code = code, NameI18n = NameJson(write.Name!), LocationId = write.LocationId, Status = "active",
            RowVersion = 1, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId,
        };
        db.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Created(new { row.Id, row.Code, row.Status });
    }

    public async Task<PeopleResult> RetireResourceAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Manage, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var row = await db.Set<Resource>().FirstOrDefaultAsync(r => r.Id == id, cancellationToken).ConfigureAwait(false);
        if (row is null || !await MayInAsync(row.CompanyId, cancellationToken, AssetPermissions.Manage).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var now = Now();
        if (await db.Set<ResourceAssignment>().AnyAsync(b => b.ResourceId == id && b.Status == "booked" && b.EndsAt > now, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(InUse);
        }

        if (row.Status == "active")
        {
            row.Status = "retired";
            EmploymentApplier.Bump(row, now, actor.UserId);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return Done(new { row.Id, row.Status });
    }

    public async Task<PeopleResult> BookingsAsync(Guid resourceId, DateTimeOffset? windowStart, DateTimeOffset? windowEnd, CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Book, cancellationToken).ConfigureAwait(false) && !await StaffAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var resource = await db.Set<Resource>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == resourceId, cancellationToken).ConfigureAwait(false);
        if (resource is null || !await MayInAsync(resource.CompanyId, cancellationToken, Booking).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        var start = windowStart ?? Now();
        var end = windowEnd ?? start.AddDays(CalendarWindowDays);
        if (end <= start || end - start > TimeSpan.FromDays(MaxCalendarWindowDays))
        {
            return PeopleResult.Invalid(PeriodInvalid);
        }

        // the calendar shows when a resource is taken, not by whom (who books what is the booker's and HR's business)
        var rows = await db.Set<ResourceAssignment>().AsNoTracking().Where(b => b.ResourceId == resourceId && b.Status == "booked" && b.StartsAt < end && b.EndsAt > start)
            .OrderBy(b => b.StartsAt).Take(500).ToListAsync(cancellationToken).ConfigureAwait(false);
        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(b => new { b.Id, b.StartsAt, b.EndsAt, mine = own is not null && b.EmploymentId == own.Id }));
    }

    public async Task<PeopleResult> BookAsync(Guid resourceId, BookingWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var staff = await MayAsync(AssetPermissions.Issue, cancellationToken).ConfigureAwait(false);
        Employment? who = own;
        if (write.EmploymentId is { } other && other != own?.Id)
        {
            // HR books for somebody else; an employee only books for themselves
            if (!staff)
            {
                return PeopleResult.Forbidden();
            }

            who = await db.Set<Employment>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == other && Current.Contains(e.Status), cancellationToken).ConfigureAwait(false);
        }
        else if (!await MayAsync(AssetPermissions.Book, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var resource = await db.Set<Resource>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == resourceId, cancellationToken).ConfigureAwait(false);
        if (resource is null || who is null || who.CompanyId != resource.CompanyId
            || !await MayInAsync(resource.CompanyId, cancellationToken, who.Id == own?.Id ? AssetPermissions.Book : AssetPermissions.Issue).ConfigureAwait(false))
        {
            return PeopleResult.NotFound;
        }

        if (resource.Status != "active")
        {
            return PeopleResult.Conflict(Retired);
        }

        var now = Now();
        if (write.StartsAt is not { } start || write.EndsAt is not { } end || end <= start || start < now.AddMinutes(-5) || end - start > TimeSpan.FromHours(MaxBookingHours))
        {
            return PeopleResult.Invalid(PeriodInvalid);
        }

        var row = new ResourceAssignment
        {
            Id = Guid.CreateVersion7(now), CompanyId = resource.CompanyId, ResourceId = resource.Id, EmploymentId = who.Id, StartsAt = start, EndsAt = end, Purpose = Text(write.Purpose, 200),
            Status = "booked", RowVersion = 1, CreatedAt = now, CreatedBy = actor.UserId, UpdatedAt = now, UpdatedBy = actor.UserId,
        };
        db.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation })
        {
            return PeopleResult.Conflict(BookingConflict); // the database refuses an overlap; no check-then-write race
        }

        return Created(new { row.Id, row.ResourceId, row.StartsAt, row.EndsAt, row.Status });
    }

    public async Task<PeopleResult> CancelBookingAsync(Guid bookingId, CancellationToken cancellationToken)
    {
        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.Set<ResourceAssignment>().FirstOrDefaultAsync(b => b.Id == bookingId, cancellationToken).ConfigureAwait(false);
        if (row is null || (row.EmploymentId != own?.Id && !await MayInAsync(row.CompanyId, cancellationToken, AssetPermissions.Issue).ConfigureAwait(false)))
        {
            return PeopleResult.NotFound; // somebody else's booking answers like one that does not exist
        }

        if (row.Status != "booked")
        {
            return PeopleResult.Conflict(NotBooked);
        }

        row.Status = "cancelled";
        EmploymentApplier.Bump(row, Now(), actor.UserId);
        if (!await SavedAsync(cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Conflict(ChangedMeanwhile);
        }

        return Done(new { row.Id, row.Status });
    }

    public async Task<PeopleResult> MyBookingsAsync(CancellationToken cancellationToken)
    {
        if (!await MayAsync(AssetPermissions.Book, cancellationToken).ConfigureAwait(false))
        {
            return PeopleResult.Forbidden();
        }

        var own = await OwnAsync(cancellationToken).ConfigureAwait(false);
        if (own is null)
        {
            return Done(Array.Empty<object>());
        }

        var now = Now();
        var rows = await db.Set<ResourceAssignment>().AsNoTracking().Where(b => b.EmploymentId == own.Id && b.Status == "booked" && b.EndsAt > now).OrderBy(b => b.StartsAt).Take(100).ToListAsync(cancellationToken).ConfigureAwait(false);
        return Done(rows.Select(b => new { b.Id, b.ResourceId, b.StartsAt, b.EndsAt, b.Purpose, b.Status }));
    }
}
