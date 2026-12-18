using System.Security.Cryptography;
using System.Text;
using Erp.BuildingBlocks.Application.Security;
using System.Text.Json;
using Erp.BuildingBlocks.Domain.Time;
using Erp.Hrm.Application.Employments;
using Erp.Hrm.Contracts.Generated;
using Erp.Hrm.Domain.Generated;
using Erp.Hrm.Infrastructure.Generated;
using Erp.Hrm.Infrastructure.Recruitment;
using Erp.Kernel.Contracts.Settings;
using Microsoft.EntityFrameworkCore;

namespace Erp.Hrm.Infrastructure.Employments.IdCards;

/// <summary>
/// The anonymous check of an ID card (slice S1.73a, FR-HRM-EMP-14, R-957; the QR code of a card opens it). It is closed (the uniform "not found") until both call limits are set
/// (<c>hrm.idcard.verify_rate_per_minute</c> and <c>hrm.idcard.verify_customer_rate_per_minute</c>, no defaults); each call is counted per client address (a keyed hash, never
/// the address) and for the whole customer in the same one-row-per-key-and-minute table as the careers page, so every host sees the same count; over a limit the answer is 429
/// with the seconds left in the minute. The answer is one word and carries no name, number, photograph, company or date; a reference that is not well formed never reaches
/// the database. The customer comes from the host name only (D-02).
/// </summary>
internal sealed class IdCardVerifier(HrmDbContext db, ISettings settings, IClock clock, EmploymentApplier applier, CareersGate counter, IFieldEncryptorProvider encryptors) : IIdCardVerifier
{
    public async Task<IdCardVerifyResult> VerifyAsync(string? caller, string? reference, CancellationToken cancellationToken)
    {
        var perAddress = Int((await settings.GetAsync(HrmSettingKeys.HrmIdcardVerifyRatePerMinute, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value);
        var perCustomer = Int((await settings.GetAsync(HrmSettingKeys.HrmIdcardVerifyCustomerRatePerMinute, SettingContext.Customer, cancellationToken).ConfigureAwait(false)).Value);
        if (perAddress <= 0 || perCustomer <= 0)
        {
            return new IdCardVerifyResult(404, IdCardRules.NotFound);
        }

        var now = clock.UtcNow;
        var minute = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, TimeSpan.Zero);
        var enc = await encryptors.GetAsync(cancellationToken).ConfigureAwait(false);
        var customerKey = enc.BlindIndex("idcard:customer"u8, CareersGate.KeyPurpose);
        var addressKey = enc.BlindIndex(Encoding.UTF8.GetBytes("idcard:address:" + CareersGate.AddressKey(caller)), CareersGate.KeyPurpose);
        var customerCalls = await counter.CountAsync(customerKey, minute, 1, now, cancellationToken).ConfigureAwait(false);
        var addressCalls = await counter.CountAsync(addressKey, minute, 1, now, cancellationToken).ConfigureAwait(false);

        // The old windows go here as on the careers page (review S1.73a L4: a customer with the careers page closed would otherwise keep every row for ever).
        if (addressCalls == 1 && RandomNumberGenerator.GetInt32(50) == 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"delete from hrm.public_rate_windows where window_start < {minute.AddHours(-1)}", cancellationToken).ConfigureAwait(false);
        }
        if (addressCalls > perAddress || customerCalls > perCustomer)
        {
            return new IdCardVerifyResult(429, RetryAfter: Math.Max(1, 60 - now.Second));
        }

        if (!IdCardRules.IsReference(reference))
        {
            return new IdCardVerifyResult(404, IdCardRules.NotFound);
        }

        // The card and its employment in one query: a card is valid only while its employment is current (review S1.73a H1).
        var card = await (from c in db.Set<IdCard>().AsNoTracking()
                          join e in db.Set<Employment>().AsNoTracking() on c.EmploymentId equals e.Id
                          where c.VerifyCode == reference
                          select new { c.CompanyId, c.Status, c.ValidTo, HasFile = c.FileId != null, EmploymentStatus = e.Status, e.SeparationDate }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (card is null)
        {
            return new IdCardVerifyResult(404, IdCardRules.NotFound);
        }

        var today = await applier.TodayAsync(card.CompanyId, now, cancellationToken).ConfigureAwait(false);
        var answer = IdCardRules.VerifyAnswer(card.Status, card.ValidTo, card.HasFile, IdCardRules.IsCurrentEmployment(card.EmploymentStatus, card.SeparationDate, today), today);
        return answer == IdCardRules.NotFound ? new IdCardVerifyResult(404, answer) : new IdCardVerifyResult(200, answer);
    }

    private static int Int(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
}
