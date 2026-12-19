using System.Text.Json;
using Microsoft.AspNetCore.Identity;

namespace Mars.Library.Model;

public static class WorkRoles
{
    public const string SiteMaster = "SiteMaster";
    public const string RepairCoordinator = "RepairCoordinator";
    public const string Technician = "Technician";
    public const string Manager = "Manager";
    public const string Administrator = "Administrator";
}

public sealed class Employee : IdentityUser<long>
{
    public required string FullName { get; set; }
    public bool IsActive { get; set; } = true;
    public bool MustChangePassword { get; set; } = true;
    public DateTime? LastSuccessfulLoginAt { get; set; }
    public uint Version { get; private set; }
}

public sealed class Site
{
    public long Id { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public bool IsActive { get; set; } = true;
}

public sealed class UserSite
{
    public long UserId { get; set; }
    public long SiteId { get; set; }
}

public sealed class FaultCategory
{
    public const string OtherCode = "OTHER";

    public long Id { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public bool IsActive { get; set; } = true;
}

public enum EquipmentMode { Reference, Working }
public enum EquipmentCondition { Operational, Limited, Stopped }
public enum EquipmentSourceKind { FactoryRegister, Passport, Act, StaffAttestation, OfficialDocument, Procurement }
public enum EquipmentEvidence { HistoricalMention, ProcurementNeed, CurrentInstance }
public enum EquipmentDocumentKind { Passport, Instruction, Act, Other, Photo }

public sealed class Equipment
{
    public long Id { get; set; }
    public required string Name { get; set; }
    public string? InventoryNumber { get; set; }
    public string? NormalizedInventoryNumber { get; private set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public long? SiteId { get; set; }
    public string? Location { get; set; }
    public long? CustodianId { get; set; }
    public DateOnly? CommissionedOn { get; set; }
    public EquipmentCondition? Condition { get; set; }
    public string? ConditionNotes { get; set; }
    public string? Notes { get; set; }
    public bool IsArchived { get; set; }
    public EquipmentMode Mode { get; set; }
    public DateTime? ReconfirmationRequiredAt { get; private set; }
    public uint Version { get; private set; }
    public ICollection<EquipmentSource> Sources { get; } = [];
}

public sealed class EquipmentSource
{
    public long Id { get; set; }
    public long EquipmentId { get; set; }
    public EquipmentSourceKind Kind { get; set; }
    public EquipmentEvidence Evidence { get; set; }
    public required string Title { get; set; }
    public DateOnly? DocumentOn { get; set; }
    public DateOnly? EvidenceOn { get; set; }
    public string? SourceUrl { get; set; }
    public required string Locator { get; set; }
    public DateTime VerifiedAt { get; set; }
    public long VerifiedById { get; set; }

    public required JsonElement ConfirmedFields { get; set; }
    public string? VerificationNotes { get; set; }
}
