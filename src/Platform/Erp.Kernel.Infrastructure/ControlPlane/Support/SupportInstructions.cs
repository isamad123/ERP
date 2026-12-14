using System.Security.Claims;
using Erp.Kernel.Infrastructure.Identity;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Erp.Kernel.Infrastructure.ControlPlane.Support;

/// <summary>
/// The control plane's signed instruction of a support grant (slice S1.63b, Build item 10, R-763): a compact JWS (ES256) signed with the platform console's own
/// token key, naming the grant, the customer database (runtime code as audience), the vendor person, the areas, the reason and the minutes. The customer's copy of
/// the grant is written from it and keeps it, so the customer can verify a request came from the vendor's control plane and that nothing in it was changed.
/// The decision itself is always checked against the control plane on every request; the copy is never the authority.
/// </summary>
public static class SupportInstructions
{
    public const string Issuer = "erp-control-plane";

    public static string Sign(TokenSigningKeys consoleKeys, Guid grantId, string runtimeCode, Guid platformUserId, string vendorName, IReadOnlyList<string> areas, string reason, int minutes, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(consoleKeys);
        ArgumentNullException.ThrowIfNull(areas);
        var claims = new List<Claim>
        {
            new("grant", grantId.ToString()),
            new("vendor", platformUserId.ToString()),
            new("vendor_name", vendorName),
            new("reason", reason),
            new("minutes", minutes.ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer32),
        };
        claims.AddRange(areas.Select(a => new Claim("area", a)));
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = runtimeCode,
            Subject = new ClaimsIdentity(claims),
            IssuedAt = now.UtcDateTime,
            SigningCredentials = new SigningCredentials(consoleKeys.Current, SecurityAlgorithms.EcdsaSha256),
        });
    }

    /// <summary>True when the instruction is signed by a console key, is for this customer database and names this grant, vendor, areas, reason and minutes.</summary>
    public static async Task<bool> VerifyAsync(TokenSigningKeys consoleKeys, string instruction, string runtimeCode, Guid grantId, string vendorRef, IReadOnlyList<string> areas, string reason, int minutes)
    {
        ArgumentNullException.ThrowIfNull(consoleKeys);
        ArgumentNullException.ThrowIfNull(areas);
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(instruction, new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = runtimeCode,
            IssuerSigningKeys = consoleKeys.Validation,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidateLifetime = false,
            RequireExpirationTime = false,
        }).ConfigureAwait(false);
        if (!result.IsValid)
        {
            return false;
        }

        var c = result.ClaimsIdentity;
        return c.FindFirst("grant")?.Value == grantId.ToString()
            && c.FindFirst("vendor")?.Value == vendorRef
            && c.FindFirst("reason")?.Value == reason
            && c.FindFirst("minutes")?.Value == minutes.ToString(System.Globalization.CultureInfo.InvariantCulture)
            && c.FindAll("area").Select(a => a.Value).Order(StringComparer.Ordinal).SequenceEqual(areas.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }
}
