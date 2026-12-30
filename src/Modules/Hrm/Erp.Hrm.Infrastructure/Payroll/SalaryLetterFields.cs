using System.Globalization;
using System.Text.Json;
using Erp.Hrm.Application.Letters;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Documents;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll;

/// <summary>
/// The salary for letters (G9, CR-235, R-3300; FR-HRM-DOC-04, -08): the arrangement in force on the day of the letter, or the first one to come for somebody who has not joined yet; and the raise: the arrangement
/// the letter's event made, else the latest one, with the one before it as it was worked out on its last day (R-3520); one that has not begun only for a letter that may tell of it (R-3523).
/// Only arrangements that stand are read (a change that waits for a second person is not one). Amounts stay in the currency they are agreed in.
/// It asks no permission: the letter service judges the person who makes the letter before it asks for a value (<see cref="Letters.LetterAccess"/>).
/// </summary>
internal sealed class SalaryLetterFields(HrmDbContext db, ISettings settings) : ILetterFieldSource
{
    public IReadOnlyList<TemplateFieldDefinition> Fields => SalaryLetterCatalog.Fields;

    public async Task<IReadOnlyDictionary<string, object?>> ValuesAsync(LetterFieldRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var rows = await CompensationPlanner.Live(db.Set<CompensationAssignment>().AsNoTracking()).Where(a => a.EmploymentId == request.EmploymentId).OrderBy(a => a.ValidFrom).ToListAsync(cancellationToken).ConfigureAwait(false);
        var day = request.AsOf;
        var current = rows.Find(a => a.ValidFrom <= day && (a.ValidTo is null || a.ValidTo > day)) ?? (rows.TrueForAll(a => a.ValidFrom > day) ? rows.FirstOrDefault() : null);
        if (current is not null)
        {
            var onDay = current.ValidFrom > day ? current.ValidFrom : day;
            var stated = await StatedAsync(current, onDay, request.Language, cancellationToken).ConfigureAwait(false);
            values[SalaryLetterCatalog.Gross] = stated.Gross;
            values[SalaryLetterCatalog.Currency] = current.CurrencyCode;
            values[SalaryLetterCatalog.Frequency] = (await PayGroupAsync(current.EmploymentId, onDay, cancellationToken).ConfigureAwait(false))?.Frequency;
            values[SalaryLetterCatalog.From] = Iso(current.ValidFrom);
            values[SalaryLetterCatalog.Parts] = stated.Parts.Select(p => new Dictionary<string, object?>(StringComparer.Ordinal) { [SalaryLetterCatalog.PartName] = p.Name, [SalaryLetterCatalog.PartAmount] = p.Amount }).ToList();
            values[SalaryLetterCatalog.Variable] = stated.Variable.Count == 0 ? null : string.Join(request.Language == LetterRules.Urdu ? "، " : ", ", stated.Variable);
        }

        var tellable = rows.Where(a => request.ComingRaise || a.ValidFrom <= day).ToList();
        var raised = (request.SourceEventId is { } e ? tellable.Find(a => a.EventId == e) : null) ?? tellable.LastOrDefault();
        if (raised is not null && rows.IndexOf(raised) is > 0 and var at)
        {
            var before = rows[at - 1];
            var last = (before.ValidTo is { } to && to < raised.ValidFrom ? to : raised.ValidFrom).AddDays(-1);
            var (old, now) = (await StatedAsync(before, last, request.Language, cancellationToken).ConfigureAwait(false), await StatedAsync(raised, raised.ValidFrom, request.Language, cancellationToken).ConfigureAwait(false));
            values[SalaryLetterCatalog.RaiseGross] = now.Gross;
            values[SalaryLetterCatalog.RaiseCurrency] = raised.CurrencyCode;
            values[SalaryLetterCatalog.RaiseFrom] = Iso(raised.ValidFrom);
            values[SalaryLetterCatalog.PreviousGross] = old.Gross;
            values[SalaryLetterCatalog.PreviousCurrency] = before.CurrencyCode;
            values[SalaryLetterCatalog.RaiseBy] = SalaryLetterRules.RaiseBy(old.Gross, before.CurrencyCode, now.Gross, raised.CurrencyCode);
        }

        // A list is asked for by the paths of its entries (salary.parts[].pay_amount) and answered whole.
        return values.Where(v => request.Paths.Any(p => p == v.Key || p.StartsWith(v.Key + "[]", StringComparison.Ordinal))).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
    }

    /// <summary>The arrangement as the payroll engine reads it on the day: the structure's parts in force, the person's own amount or percentage before the structure's.</summary>
    private async Task<StatedSalary> StatedAsync(CompensationAssignment assignment, DateOnly onDay, string language, CancellationToken ct)
    {
        var parts = await (from s in db.Set<SalaryStructureComponent>().AsNoTracking()
                           join c in db.Set<PayComponent>().AsNoTracking() on s.ComponentId equals c.Id
                           where s.StructureId == assignment.StructureId && s.ValidFrom <= onDay && (s.ValidTo == null || s.ValidTo > onDay)
                           select new { c.Id, c.Code, c.Kind, c.NameI18n, s.EvaluationOrder, c.PayslipOrder, s.DefaultAmount, s.DefaultPercent }).ToListAsync(ct).ConfigureAwait(false);
        var ids = parts.Select(p => p.Id).ToList();
        var lines = await db.Set<CompensationLine>().AsNoTracking().Where(l => l.AssignmentId == assignment.Id).ToDictionaryAsync(l => l.ComponentId, ct).ConfigureAwait(false);
        var versions = (await db.Set<PayComponentVersion>().AsNoTracking().Where(v => ids.Contains(v.ComponentId) && v.ValidFrom <= onDay && (v.ValidTo == null || v.ValidTo > onDay)).ToListAsync(ct).ConfigureAwait(false))
            .GroupBy(v => v.ComponentId).ToDictionary(g => g.Key, g => g.MaxBy(v => v.ValidFrom)!);
        // Rounded as the payroll run rounds a line (PaySnapshotBuilder.ContextAsync): the currency's decimals, the pay group's way of rounding before the company's.
        var decimals = (await db.Database.SqlQuery<int>($"select decimals as \"Value\" from ref.currencies where code = {assignment.CurrencyCode}").ToListAsync(ct).ConfigureAwait(false)).FirstOrDefault(2);
        var setting = (await settings.GetAsync(HrmSettingKeys.HrmPayRoundingMode, new SettingContext(assignment.CompanyId, null), ct).ConfigureAwait(false)).Value;
        var mode = (await PayGroupAsync(assignment.EmploymentId, onDay, ct).ConfigureAwait(false))?.RoundingMode ?? (setting.ValueKind == JsonValueKind.String ? setting.GetString() : null);
        return SalaryLetterRules.Of([.. parts.Select(p =>
        {
            var line = lines.GetValueOrDefault(p.Id);
            var version = versions.GetValueOrDefault(p.Id);
            return new SalaryPart(p.Id, p.Code, Name(p.NameI18n, language) ?? p.Code, p.Kind == "earning", p.EvaluationOrder, p.PayslipOrder, version?.Method ?? string.Empty, version?.BaseComponentIds ?? [], IsStatutory(version?.StatutoryFlags),
                line?.Amount ?? p.DefaultAmount, line?.Percent ?? p.DefaultPercent);
        })], decimals, PayRounding.Mode(mode));
    }

    /// <summary>The person's pay group on the day (how often they are paid, how payroll rounds); null without one.</summary>
    private async Task<PayGroup?> PayGroupAsync(Guid employmentId, DateOnly onDay, CancellationToken ct) =>
        await (from a in db.Set<EmploymentAssignment>().AsNoTracking()
               join g in db.Set<PayGroup>().AsNoTracking() on a.PayGroupId equals g.Id
               where a.EmploymentId == employmentId && a.ValidFrom <= onDay && (a.ValidTo == null || a.ValidTo > onDay)
               select g).FirstOrDefaultAsync(ct).ConfigureAwait(false);

    private static bool IsStatutory(JsonDocument? flags) => flags?.RootElement is { ValueKind: JsonValueKind.Object } f && f.TryGetProperty("statutory", out var v) && v.ValueKind == JsonValueKind.True;

    private static string? Name(JsonDocument? names, string language)
    {
        string? Of(string key) => names?.RootElement is { ValueKind: JsonValueKind.Object } n && n.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
        return Of(language) ?? Of("en");
    }

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
