using System.Text.Json;
using System.Text.RegularExpressions;
using Erp.BuildingBlocks.Application.Security;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Kernel.Application.Identity;
using Erp.Kernel.Contracts.Generated;
using Erp.Kernel.Contracts.Settings;
using Erp.Kernel.Contracts.Views;
using Erp.Kernel.Domain.Generated.Cfg;
using Erp.Kernel.Infrastructure.Generated;
using Erp.Kernel.Infrastructure.Identity;
using Erp.BuildingBlocks.Application.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Erp.Kernel.Infrastructure.Views;

/// <summary>
/// The home page set-up per role (slice S1.91, CR-217; FR-HRM-SSP-06, -11). It only arranges: it gives no access. Writes go through the kernel context,
/// so the change log records them (S1.07).
/// </summary>
public sealed partial class HomeLayoutService(
    KernelDbContext db, ITenantConnectionProvider database, ICurrentActor actor, MenuCatalog menu, IClock clock, ICallerAccess caller, ISettings settings) : IHomeLayoutService
{
    private const int Ok = 200;
    private const int BadRequest = 400;
    private const int NotFound = 404;
    private const int Conflict = 409;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public async Task<HomeSetupView> SetupAsync(CancellationToken cancellationToken)
    {
        var roles = await db.Set<Domain.Generated.Iam.Role>().AsNoTracking().Where(r => !r.IsDeleted && r.IsActive)
            .OrderBy(r => r.Code).ToListAsync(cancellationToken).ConfigureAwait(false);
        var active = roles.Select(r => r.Id).ToHashSet();
        var layouts = await db.Set<HomeLayout>().AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        return new HomeSetupView(
            layouts.Where(h => active.Contains(h.RoleId))
                .OrderBy(h => h.Position).ThenBy(h => roles.First(r => r.Id == h.RoleId).Code, StringComparer.Ordinal)
                .Select(Item).ToList(),
            roles.Select(r => new HomeRole(r.Id, r.Code, SavedViewService.Names(r.NameI18n))).ToList(),
            await caller.CoversCompanyAsync(HomeLayoutPermissions.Update, null, cancellationToken).ConfigureAwait(false));
    }

    public async Task<HomeOutcome> SaveAsync(Guid roleId, HomeLayoutWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!await db.Set<Domain.Generated.Iam.Role>().AnyAsync(r => r.Id == roleId && !r.IsDeleted && r.IsActive, cancellationToken).ConfigureAwait(false))
        {
            return Fail(NotFound, "errors.data.not_found");
        }

        if (Check(write) is { } invalid)
        {
            return invalid;
        }

        if (write.Language is { } language && !HomeLayoutStore.Languages((await settings.GetAsync(KernelSettingKeys.LocLanguagesEnabled, new SettingContext(null, actor.UserId), cancellationToken).ConfigureAwait(false)).Value).Contains(language))
        {
            return Fail(BadRequest, "errors.home.invalid_language", "language");
        }

        var now = clock.UtcNow;
        var row = await db.Set<HomeLayout>().FirstOrDefaultAsync(h => h.RoleId == roleId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            if (write.RowVersion is not null)
            {
                return Fail(Conflict, "errors.data.concurrency_conflict");
            }

            var last = await db.Set<HomeLayout>().MaxAsync(h => (int?)h.Position, cancellationToken).ConfigureAwait(false);
            row = new HomeLayout
            {
                Id = Guid.CreateVersion7(now),
                RoleId = roleId,
                Position = (last ?? 0) + 1,
                CreatedAt = now,
                CreatedBy = actor.UserId,
                RowVersion = 0,
            };
            db.Add(row);
        }
        else if (write.RowVersion is not { } version || version != row.RowVersion)
        {
            return Fail(Conflict, "errors.data.concurrency_conflict");
        }

        row.Tiles = Document(write.Tiles ?? []);
        row.Cards = Document(write.Cards ?? []);
        row.Links = Document(write.Links ?? []);
        row.Welcome = write.Welcome is { } w && !string.IsNullOrWhiteSpace(w.En) ? Document(new HomeWelcome(w.En.Trim(), w.Ur.Trim())) : null;
        row.Language = write.Language;
        row.RowVersion++;
        row.UpdatedAt = now;
        row.UpdatedBy = actor.UserId;
        return await SaveAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<HomeOutcome> ReorderAsync(HomeOrderWrite write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (write.Roles is not { Count: > 0 } wanted || wanted.Any(x => x is null) || wanted.Select(x => x.RoleId).Distinct().Count() != wanted.Count)
        {
            return Fail(BadRequest, "errors.home.invalid_order", "roles");
        }

        var rows = await db.Set<HomeLayout>().OrderBy(h => h.Position).ThenBy(h => h.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (wanted.Any(x => rows.All(h => h.RoleId != x.RoleId)))
        {
            return Fail(NotFound, "errors.data.not_found");
        }

        var listed = wanted.Select(x => (Row: rows.First(h => h.RoleId == x.RoleId), x.RowVersion)).ToList();
        if (listed.Any(x => x.Row.RowVersion != x.RowVersion))
        {
            return Fail(Conflict, "errors.data.concurrency_conflict");
        }

        var ordered = listed.Select(x => x.Row).Concat(rows.Where(h => listed.All(x => x.Row.Id != h.Id))).ToList();
        var now = clock.UtcNow;
        for (var i = 0; i < ordered.Count; i++)
        {
            var row = ordered[i];
            if (row.Position == i + 1)
            {
                continue;
            }

            row.Position = i + 1;
            row.RowVersion++;
            row.UpdatedAt = now;
            row.UpdatedBy = actor.UserId;
        }

        return await SaveAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<HomeOutcome> DeleteAsync(Guid roleId, long rowVersion, CancellationToken cancellationToken)
    {
        var row = await db.Set<HomeLayout>().FirstOrDefaultAsync(h => h.RoleId == roleId, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return Fail(NotFound, "errors.data.not_found");
        }

        if (row.RowVersion != rowVersion)
        {
            return Fail(Conflict, "errors.data.concurrency_conflict");
        }

        db.Remove(row);
        return await SaveAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<MyHomeView> MineAsync(CancellationToken cancellationToken)
    {
        await using var c = await IdentityDb.OpenAsync(database.DataSource, cancellationToken).ConfigureAwait(false);
        var found = await HomeLayoutStore.ResolveAsync(c, null, actor.UserId, DateOnly.FromDateTime(clock.UtcNow.UtcDateTime), cancellationToken).ConfigureAwait(false);
        return new MyHomeView(found is null ? null : new MyHomeLayout(found.Role, found.Tiles, found.Links, found.Welcome));
    }

    private HomeOutcome? Check(HomeLayoutWrite write)
    {
        if (!Valid(write.Tiles ?? [], HomeLayoutLimits.Tiles))
        {
            return Fail(BadRequest, "errors.home.invalid_tiles", "tiles");
        }

        var cards = write.Cards ?? [];
        if (!Valid(cards, HomeLayoutLimits.Cards) || cards.Any(x => x.Id == HomeLayoutLimits.AlwaysShownCard && !x.Shown))
        {
            return Fail(BadRequest, "errors.home.invalid_cards", "cards");
        }

        // R-2743: a quick link is a screen of the menu that has one address of its own; an address is never stored.
        var links = write.Links ?? [];
        if (links.Count > HomeLayoutLimits.Links || links.Distinct().Count() != links.Count
            || links.Any(x => !menu.Screens.Any(s => s.Id == x && !s.Path.Contains(':', StringComparison.Ordinal))))
        {
            return Fail(BadRequest, "errors.home.invalid_links", "links");
        }

        if (write.Welcome is { } w)
        {
            var en = w.En?.Trim() ?? string.Empty;
            var ur = w.Ur?.Trim() ?? string.Empty;
            if ((en.Length == 0) != (ur.Length == 0))
            {
                return Fail(BadRequest, "errors.home.welcome_both", "welcome");
            }

            if (en.Length > HomeLayoutLimits.WelcomeLength || ur.Length > HomeLayoutLimits.WelcomeLength)
            {
                return Fail(BadRequest, "errors.home.welcome_long", "welcome");
            }
        }

        return write.Language is null or "en" or "ur" ? null : Fail(BadRequest, "errors.home.invalid_language", "language");
    }

    private static bool Valid(IReadOnlyList<HomeTile> items, int most) =>
        items.Count <= most && items.All(t => t?.Id is not null && CodePattern().IsMatch(t.Id)) && items.Select(t => t.Id).Distinct().Count() == items.Count;

    private async Task<HomeOutcome> SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return Fail(Conflict, "errors.data.concurrency_conflict");
        }

        db.ChangeTracker.Clear();
        return new HomeOutcome(await SetupAsync(cancellationToken).ConfigureAwait(false), Ok);
    }

    private static HomeLayoutItem Item(HomeLayout h) => new(
        h.RoleId, h.Position, Read<List<HomeTile>>(h.Tiles), Read<List<HomeTile>>(h.Cards), Read<List<string>>(h.Links),
        h.Welcome is null ? null : Read<HomeWelcome>(h.Welcome), h.Language?.Trim(), h.RowVersion);

    private static T Read<T>(JsonDocument document) => document.RootElement.Deserialize<T>(Options)!;

    private static JsonDocument Document<T>(T value) => JsonSerializer.SerializeToDocument(value, Options);

    private static HomeOutcome Fail(int status, string key, string? field = null) => new(null, status, key, field);

    [GeneratedRegex("^[a-z][a-z0-9_-]{0,59}$")]
    private static partial Regex CodePattern();
}
