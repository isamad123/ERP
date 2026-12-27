using System.Text.Json;
using Erp.Hrm.Application.Privacy;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Privacy;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Privacy;

/// <summary>The person a privacy request is about, as the HR module knows them: the person row, every employment (newest first) and the subject handed to the sources.</summary>
internal sealed record PrivacySubject(Person Person, IReadOnlyList<Employment> Employments, PersonalDataSubject Subject)
{
    /// <summary>The employment that places the request: the newest current one, else the newest.</summary>
    public Employment? Latest => Employments.FirstOrDefault(e => PrivacyPlanner.CurrentStatuses.Contains(e.Status)) ?? (Employments.Count > 0 ? Employments[0] : null);
}

/// <summary>
/// Works out the plan of an erasure from what every registered <see cref="IPersonalDataSource"/> holds (slice S1.53a; rules in <see cref="PrivacyRules"/>): the facts about
/// the person (still employed, the end of the last employment, a file under legal hold) and the retention periods of the company (settings
/// <c>hrm.privacy.retention.&lt;category&gt;</c>, no default: the customer or a validated country pack sets them, AS-4).
/// </summary>
internal sealed class PrivacyPlanner(HrmDbContext db, IEnumerable<IPersonalDataSource> sources, IPersonalFiles files, ISettings settings)
{
    public static readonly string[] CurrentStatuses = ["pre_joining", "active", "on_notice"];

    /// <summary>The categories whose period is a setting (the kept categories that do not hold the identity back need none).</summary>
    public static readonly string[] RetentionKeys =
    [
        PrivacyRules.Identity, HrmPersonalData.Contact, HrmPersonalData.Family, HrmPersonalData.Qualifications, HrmPersonalData.Documents, HrmPersonalData.Requests,
        HrmPersonalData.EmploymentRecords, HrmPersonalData.Time, HrmPersonalData.Tasks, HrmPersonalData.Payroll,
    ];

    public const string SettingPrefix = "hrm.privacy.retention.";

    /// <summary>Every source, the kernel's last: its audit values are destroyed after every other module has written its changes.</summary>
    public IReadOnlyList<IPersonalDataSource> Sources { get; } = [.. sources.OrderBy(s => s.ModuleCode == "kernel" ? 1 : 0).ThenBy(s => s.ModuleCode, StringComparer.Ordinal)];

    public IReadOnlyList<PersonalDataCategory> Categories => [.. Sources.SelectMany(s => s.Categories)];

    public async Task<PrivacySubject?> SubjectAsync(Guid personId, Guid actor, CancellationToken ct)
    {
        var person = await db.Set<Person>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == personId, ct).ConfigureAwait(false);
        if (person is null)
        {
            return null;
        }

        var employments = await db.Set<Employment>().AsNoTracking().Where(e => e.PersonId == personId).OrderByDescending(e => e.JoiningDate).ThenByDescending(e => e.Id).ToListAsync(ct).ConfigureAwait(false);
        var users = employments.Where(e => e.UserRef != null).Select(e => e.UserRef!.Value).Distinct().ToList();

        // Duplicate records merged into this person (FR-HRM-EMP-18) keep their own names and dates: they are the same human's data (review S1.53a finding 5).
        var merged = new List<Guid>();
        var frontier = new List<Guid> { personId };
        while (frontier.Count > 0 && merged.Count < 100)
        {
            var next = await db.Set<Person>().AsNoTracking().Where(p => p.MergedIntoPersonId != null && frontier.Contains(p.MergedIntoPersonId.Value)).Select(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
            next.RemoveAll(id => id == personId || merged.Contains(id));
            merged.AddRange(next);
            frontier = next;
        }

        return new PrivacySubject(person, employments, new PersonalDataSubject(personId, [.. employments.Select(e => e.Id)], users, actor, merged));
    }

    /// <summary>The facts of <see cref="PrivacyRules.Facts"/>: the last employment's end is its separation date (a cancelled hire ends on its joining date).</summary>
    public async Task<PrivacyRules.Facts> FactsAsync(PrivacySubject subject, DateOnly today, CancellationToken ct)
    {
        var active = subject.Employments.Any(e => CurrentStatuses.Contains(e.Status));
        DateOnly? ended = active || subject.Employments.Count == 0 ? null : subject.Employments.Max(e => e.SeparationDate ?? e.JoiningDate);
        return new PrivacyRules.Facts(active, ended, await HeldAsync(subject, ct).ConfigureAwait(false), today);
    }

    /// <summary>Whether any file of the person's records is under legal hold (KRN-DOC-04).</summary>
    public async Task<bool> HeldAsync(PrivacySubject subject, CancellationToken ct)
    {
        var hr = Sources.OfType<HrmPersonalData>().FirstOrDefault();
        if (hr is null)
        {
            return false;
        }

        var (owners, named) = await hr.FileReferencesAsync(subject.Subject, ct).ConfigureAwait(false);
        return (await files.ListAsync(owners, named, ct).ConfigureAwait(false)).Any(f => f.LegalHold);
    }

    /// <summary>The retention period of each category with a setting, for the company (the effective value and the layer it came from).</summary>
    public async Task<IReadOnlyDictionary<string, PrivacyRules.Period>> PeriodsAsync(Guid companyId, CancellationToken ct)
    {
        var periods = new Dictionary<string, PrivacyRules.Period>(StringComparer.Ordinal);
        foreach (var key in RetentionKeys)
        {
            var effective = await settings.GetAsync(SettingPrefix + key, new SettingContext(companyId, null), ct).ConfigureAwait(false);
            var months = effective.Value.ValueKind == JsonValueKind.Number && effective.Value.TryGetInt32(out var m) && m > 0 ? m : 0;
            periods[key] = new PrivacyRules.Period(months, effective.Layer);
        }

        // S1.64c (R-980): kept punch positions follow the evidence retention, counted here from the end of the last employment (the purge job clears each one earlier,
        // from its own retention day). Not set: no position is kept at all (R-871), so there is nothing to erase.
        var evidence = await settings.GetAsync(HrmSettingKeys.HrmAttEvidenceRetentionMonths, new SettingContext(companyId, null), ct).ConfigureAwait(false);
        periods[HrmPersonalData.Location] = new PrivacyRules.Period(
            evidence.Value.ValueKind == JsonValueKind.Number && evidence.Value.TryGetInt32(out var e) && e > 0 ? e : 0, evidence.Layer);

        // S1.81b (R-1944): the company's trail retention, in whole months rounded up; none while the company has no trail rules (then it has no position either).
        var days = await db.Set<TrailPolicy>().AsNoTracking().Where(p => p.CompanyId == companyId).OrderByDescending(p => p.VersionNo).Select(p => (int?)p.RetentionDays).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (days is { } kept)
        {
            periods[HrmPersonalData.Trails] = new PrivacyRules.Period((kept + 29) / 30, "company");
        }

        return periods;
    }

    public async Task<IReadOnlyList<PrivacyRules.CategoryState>> StatesAsync(PrivacySubject subject, CancellationToken ct)
    {
        var holdings = new List<PersonalDataHolding>();
        foreach (var source in Sources)
        {
            holdings.AddRange(await source.HoldingsAsync(subject.Subject, ct).ConfigureAwait(false));
        }

        return PrivacyRules.States(Categories, holdings);
    }

    /// <summary>The plan of an erasure of <paramref name="asked"/> (every category when empty) on <paramref name="today"/>.</summary>
    public async Task<IReadOnlyList<PrivacyRules.PlanItem>> PlanAsync(PrivacySubject subject, IReadOnlyCollection<string> asked, Guid companyId, DateOnly today, CancellationToken ct)
    {
        var states = await StatesAsync(subject, ct).ConfigureAwait(false);
        var facts = await FactsAsync(subject, today, ct).ConfigureAwait(false);
        var periods = await PeriodsAsync(companyId, ct).ConfigureAwait(false);
        return PrivacyRules.Plan(states, asked, periods, facts);
    }

    /// <summary>
    /// Applies the allowed categories of a plan one at a time, source by source (the kernel last) and the identity last of its source. <paramref name="starting"/> and <paramref name="finished"/> are called around
    /// every step, so that what was done is on record before the next one begins (S1.93, R-2847). A step that fails stops the rest: what was done stays done (every step is idempotent), and the request is
    /// completed again later.
    /// </summary>
    public async Task ApplyAsync(PrivacySubject subject, IReadOnlyCollection<string> allowed, string reason, Func<string, Task> starting, Func<PersonalDataErased, Task> finished, CancellationToken ct)
    {
        foreach (var source in Sources)
        {
            foreach (var category in source.Categories.Where(c => c.Action != PersonalDataActions.Keep && allowed.Contains(c.Code)).Select(c => c.Code).OrderBy(c => c == PrivacyRules.Identity))
            {
                await starting(category).ConfigureAwait(false);
                foreach (var erased in await source.EraseAsync(subject.Subject, [category], reason, ct).ConfigureAwait(false))
                {
                    await finished(erased).ConfigureAwait(false);
                }
            }
        }
    }
}
