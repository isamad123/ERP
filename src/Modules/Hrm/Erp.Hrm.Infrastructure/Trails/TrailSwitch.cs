using System.Globalization;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Trails;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Infrastructure.Attendance;
using Erp.Kernel.Contracts.Settings;

namespace Erp.Hrm.Infrastructure.Trails;

/// <summary>
/// The rules of the switch (slice S1.81b; R-1914, R-1935): <c>hrm.trail.enabled</c> is refused until everything it needs is there, and the record of the legal review keeps a name and a day,
/// not one to come, and is never emptied while the switch is on. The settings service asks before a change is held or written; <see cref="TrailGate"/> asks the same again at every use.
/// </summary>
internal sealed class TrailSwitch(string key, TrailGate gate, AttendanceSettingReader settings, IClock clock) : ISettingChangeGuard
{
    public string Key => key;

    public async Task<string?> ProblemAsync(Guid? companyId, JsonElement? newValue, CancellationToken cancellationToken)
    {
        if (companyId is not { } company)
        {
            return null; // company layer only: the settings service refuses any other
        }

        if (key == HrmSettingKeys.HrmTrailEnabled)
        {
            return newValue is { ValueKind: JsonValueKind.True } ? (await gate.ReadyAsync(company, cancellationToken).ConfigureAwait(false)).Refusal : null;
        }

        var text = newValue is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return await settings.BoolAsync(HrmSettingKeys.HrmTrailEnabled, company, cancellationToken).ConfigureAwait(false) ? TrailErrors.LegalReviewInUse : null;
        }

        // A day in the server's time zone plus one, so a company ahead of it can record today.
        return key == HrmSettingKeys.HrmTrailLegalReviewOn && (!TryDay(text, out var day) || day > DateOnly.FromDateTime(clock.UtcNow.UtcDateTime).AddDays(1)) ? TrailErrors.LegalDateInvalid : null;
    }

    public static bool TryDay(string? text, out DateOnly day) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
}
