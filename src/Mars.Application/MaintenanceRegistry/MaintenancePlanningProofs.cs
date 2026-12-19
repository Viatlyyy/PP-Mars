using System.Security.Cryptography;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Microsoft.AspNetCore.DataProtection;

namespace Mars.Application.MaintenanceRegistry;

public sealed class MaintenancePlanningProofs(IDataProtectionProvider provider)
{
    public string Template(long actorId, MaintenanceTemplate row) =>
        Protect("template", Fingerprint(actorId, row));

    internal bool MatchesTemplate(long actorId, MaintenanceTemplate row, string? token) =>
        Matches("template", token, Fingerprint(actorId, row));

    internal string Overlap(object facts) => Protect("overlap", Fingerprint(facts));

    internal bool MatchesOverlap(string? token, object facts) => Matches("overlap", token, Fingerprint(facts));

    private static string Fingerprint(long actorId, MaintenanceTemplate row) =>
        Fingerprint(new { Actor = actorId, row.Id, row.SiteId, row.IsActive, row.Name, row.EquipmentType, row.Checklist });

    private static string Fingerprint(object facts) => Convert.ToHexString(EquipmentTransactions.Hash(facts));

    private string Protect(string purpose, string fingerprint) =>
        provider.CreateProtector("Mars.Maintenance.Planning.v1", purpose).ToTimeLimitedDataProtector()
            .Protect(fingerprint, TimeSpan.FromMinutes(30));

    private bool Matches(string purpose, string? token, string fingerprint)
    {
        if (token is not { Length: > 0 and <= 4000 })
            return false;
        try
        {
            return string.Equals(provider.CreateProtector("Mars.Maintenance.Planning.v1", purpose)
                .ToTimeLimitedDataProtector().Unprotect(token), fingerprint, StringComparison.Ordinal);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
