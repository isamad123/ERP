using System.Text;
using System.Text.Json;
using Erp.BuildingBlocks.Application.Security;
using Erp.Hrm.Application.Payroll;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Contracts.Payroll;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Employments;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Payroll.Payslips;

/// <summary>
/// The password of an employee's protected payslip copy (slice S1.40 Q2; FR-HRM-PAY-28). The rule is the company's setting <c>hrm.pay.slip_password_rule</c>: the employee's own slip password, kept
/// sealed under the customer's data key (never in clear), or the last digits of the national ID followed by the year of birth, worked out when the copy is made and never kept. The password lives
/// in memory only for the moment the copy is made: it is not logged, not audited, not returned and not e-mailed.
/// </summary>
internal sealed class PayslipPasswords(HrmDbContext db, ISettings settings, IFieldEncryptorProvider keys)
{
    public const string Purpose = "hrm.payslip_passwords.secret";

    public async Task<string> RuleAsync(Guid companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmPaySlipPasswordRule, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.String && value.GetString() == PayslipPasswordRules.IdDigitsBirthYear ? PayslipPasswordRules.IdDigitsBirthYear : PayslipPasswordRules.UserSet;
    }

    public async Task<int> MinLengthAsync(Guid? companyId, CancellationToken ct)
    {
        var value = (await settings.GetAsync(HrmSettingKeys.HrmPaySlipPasswordMinLength, new SettingContext(companyId, null), ct).ConfigureAwait(false)).Value;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= 6 ? n : 8;
    }

    /// <summary>The password for this employment by the company's rule; the error key says why there is none (nothing is guessed).</summary>
    public async Task<(string? Password, string? Error)> ForAsync(Employment employment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(employment);
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        if (await RuleAsync(employment.CompanyId, ct).ConfigureAwait(false) == PayslipPasswordRules.UserSet)
        {
            var row = await db.Set<PayslipPassword>().AsNoTracking().FirstOrDefaultAsync(p => p.EmploymentId == employment.Id, ct).ConfigureAwait(false);
            if (row is null)
            {
                return (null, PayslipErrors.PasswordNotSet);
            }

            try
            {
                return (Encoding.UTF8.GetString(enc.Decrypt(row.Secret, Purpose)), null);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return (null, PayslipErrors.PasswordUnavailable);
            }
        }

        var digits = (await settings.GetAsync(HrmSettingKeys.HrmPaySlipPasswordIdDigits, new SettingContext(employment.CompanyId, null), ct).ConfigureAwait(false)).Value;
        var count = digits.ValueKind == JsonValueKind.Number && digits.TryGetInt32(out var d) ? d : 4;
        var kinds = (await settings.GetAsync(HrmSettingKeys.HrmPaySlipPasswordIdKinds, new SettingContext(employment.CompanyId, null), ct).ConfigureAwait(false)).Value;
        var wanted = kinds.ValueKind == JsonValueKind.Array ? kinds.EnumerateArray().Where(k => k.ValueKind == JsonValueKind.String).Select(k => k.GetString()!).ToList() : [];
        var person = await db.Set<Person>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == employment.PersonId, ct).ConfigureAwait(false);
        if (wanted.Count == 0 || person?.DateOfBirth is not { } born)
        {
            return (null, PayslipErrors.PasswordUnavailable);
        }

        var identifiers = await db.Set<PersonIdentifier>().AsNoTracking().Where(i => i.PersonId == employment.PersonId && wanted.Contains(i.Kind)).ToListAsync(ct).ConfigureAwait(false);
        var chosen = identifiers.OrderBy(i => wanted.IndexOf(i.Kind)).FirstOrDefault();
        if (chosen is null)
        {
            return (null, PayslipErrors.PasswordUnavailable);
        }

        try
        {
            var made = PayslipRules.IdDigitsBirthYear(Encoding.UTF8.GetString(enc.Decrypt(chosen.Value, Infrastructure.People.PersonService.ValuePurpose)), count, born.Year);
            return made is null ? (null, PayslipErrors.PasswordUnavailable) : (made, null);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return (null, PayslipErrors.PasswordUnavailable);
        }
    }

    /// <summary>Seals the password for the employment (a new one replaces the old).</summary>
    public async Task SetAsync(Guid employmentId, string password, DateTimeOffset now, Guid by, CancellationToken ct)
    {
        var enc = await keys.GetAsync(ct).ConfigureAwait(false);
        var sealedValue = enc.Encrypt(Encoding.UTF8.GetBytes(password), Purpose);
        var row = await db.Set<PayslipPassword>().FirstOrDefaultAsync(p => p.EmploymentId == employmentId, ct).ConfigureAwait(false);
        if (row is null)
        {
            db.Add(new PayslipPassword { Id = Guid.CreateVersion7(now), EmploymentId = employmentId, Secret = sealedValue, SetAt = now, CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by });
            return;
        }

        row.Secret = sealedValue;
        row.SetAt = now;
        EmploymentApplier.Bump(row, now, by);
    }
}
