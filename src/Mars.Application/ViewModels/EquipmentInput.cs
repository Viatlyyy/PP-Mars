using System.Globalization;
using Mars.Library.Model;
using Microsoft.AspNetCore.WebUtilities;

namespace Mars.Application.ViewModels;

public enum EquipmentBadge { Archived, Stopped, Maintenance, Repair, Limited, Operational, Reference }

public sealed class EquipmentQuery
{
    public string? Q { get; set; }
    public long? SiteId { get; set; }
    public EquipmentBadge? Status { get; set; }
    public bool Attention { get; set; }
    public bool Archived { get; set; }
    public string? Sort { get; set; }
    public int Page { get; set; } = 1;
    public int Size { get; set; } = 10;

    public void Normalize(bool references)
    {
        Q = Q?.Trim();
        if (Q is { Length: > 0 })
            Q = string.Concat(Q.EnumerateRunes().Where(character => !System.Text.Rune.IsControl(character))
                .Take(100).Select(character => character.ToString()));
        if (SiteId <= 0)
            SiteId = null;
        if (Status is { } status && (!Enum.IsDefined(status) || references || status is EquipmentBadge.Reference or EquipmentBadge.Archived))
            Status = null;
        if (Archived || references)
        {
            Attention = false;
            Status = null;
        }
        Size = Size is 10 or 25 or 50 ? Size : 10;
        Page = Math.Max(1, Page);
        Sort = Sort is "inventory-desc" or "name" or "name-desc" ? Sort : null;
    }

    public Dictionary<string, string?> Values(int? page = null) => new()
    {
        ["q"] = string.IsNullOrEmpty(Q) ? null : Q,
        ["siteId"] = SiteId?.ToString(CultureInfo.InvariantCulture),
        ["status"] = Status?.ToString(),
        ["attention"] = Attention ? "true" : null,
        ["archived"] = Archived ? "true" : null,
        ["sort"] = Sort,
        ["page"] = (page ?? Page) > 1 ? (page ?? Page).ToString(CultureInfo.InvariantCulture) : null,
        ["size"] = Size != 10 ? Size.ToString(CultureInfo.InvariantCulture) : null
    };
}

public sealed class EquipmentDetailQuery
{
    public string? Tab { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public RepairStatus? RepairStatus { get; set; }
    public MaintenanceStatus? MaintenanceStatus { get; set; }
    public string? MaintenanceBack { get; set; }
    public bool Older { get; set; }
    public int Page { get; set; } = 1;

    public void Normalize()
    {
        Tab = Tab is "documents" or "history" or "sources" or "maintenance" ? Tab : "repairs";
        Page = Math.Max(1, Page);
        if (RepairStatus is { } state && !Enum.IsDefined(state))
            RepairStatus = null;
        if (MaintenanceStatus is { } maintenance && !Enum.IsDefined(maintenance))
            MaintenanceStatus = null;
    }
}

public sealed class EquipmentInput
{
    public Guid CommandId { get; set; }
    public uint? Version { get; set; }
    public string? Name { get; set; }
    public string? InventoryNumber { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public long? SiteId { get; set; }
    public string? Location { get; set; }
    public long? CustodianId { get; set; }
    public DateOnly? CommissionedOn { get; set; }
    public EquipmentCondition? Condition { get; set; }
    public string? ConditionNotes { get; set; }
    public string? Notes { get; set; }
    public string? Reason { get; set; }
    public bool Confirmed { get; set; }
    public EquipmentSourceInput Source { get; set; } = new();

    public static EquipmentInput From(Equipment machine) => new()
    {
        CommandId = Guid.NewGuid(), Version = machine.Version, Name = machine.Name, InventoryNumber = machine.InventoryNumber,
        Model = machine.Model, SerialNumber = machine.SerialNumber, SiteId = machine.SiteId, Location = machine.Location,
        CustodianId = machine.CustodianId, CommissionedOn = machine.CommissionedOn, Condition = machine.Condition,
        ConditionNotes = machine.ConditionNotes, Notes = machine.Notes
    };
}

public sealed class EquipmentSourceInput
{
    public EquipmentSourceKind? Kind { get; set; }
    public EquipmentEvidence? Evidence { get; set; }
    public string? Title { get; set; }
    public DateOnly? DocumentOn { get; set; }
    public DateOnly? EvidenceOn { get; set; }
    public string? SourceUrl { get; set; }
    public string? Locator { get; set; }
    public string? VerificationNotes { get; set; }
    public string[] Fields { get; set; } = [];
    public IFormFile? File { get; set; }
    public bool Confirmed { get; set; }

    public bool Present => Kind is not null || Evidence is not null || !string.IsNullOrWhiteSpace(Title) ||
        DocumentOn is not null || EvidenceOn is not null || !string.IsNullOrWhiteSpace(SourceUrl) ||
        !string.IsNullOrWhiteSpace(Locator) || !string.IsNullOrWhiteSpace(VerificationNotes) ||
        Fields.Length != 0 || File is not null || Confirmed;
}

public sealed record EquipmentSiteOption(long Id, string Name);
public sealed record EquipmentPersonOption(long Id, string Name, long[] Sites);
public sealed record EquipmentRow(long Id, string? InventoryNumber, string Name, string? Model, string? Site,
    EquipmentBadge Badge, int OpenRepairs, bool Attention)
{
    public DateTime? NearestMaintenanceAt { get; init; }
}
public sealed record EquipmentMaintenanceRow(long Id, string Title, DateTime PlannedStartAt, DateTime PlannedEndAt,
    MaintenanceStatus Status, string? Assignee, bool IsVoided, bool IsOverdue);
public sealed record EquipmentFactRow(string Name, string Value);
public sealed record EquipmentSourceRow(long Id, EquipmentSourceKind Kind, EquipmentEvidence Evidence, string Title,
    DateOnly? DocumentOn, DateOnly? EvidenceOn, string? SourceUrl, string Locator, DateTime VerifiedAt,
    string Verifier, string? Notes, EquipmentFactRow[] Fields, Guid? FileId);
public sealed record EquipmentRepairRow(long Id, string Number, string Subject, DateTime CreatedAt, RepairStatus Status,
    string? Assignee, DateTime? LastResultAt);
public sealed record EquipmentHistoryRow(long Id, DateTime At, string? ActorName, string Action, string? Reason,
    EquipmentFactRow[] Previous, EquipmentFactRow[] Next);
public sealed record EquipmentDocumentRow(Guid Id, EquipmentDocumentKind? Kind, string? Title, string? Revision,
    string OriginalName, string MediaType, long SizeBytes, string Author, DateTime UploadedAt, DateTime? ReplacedAt,
    FileState State, DateTime? HiddenAt, string? HiddenBy, string? HiddenReason, long? EquipmentSourceId)
{
    public bool IsCurrent => State == FileState.Ready && ReplacedAt is null;
}

public sealed class EquipmentListPage(string basePath, bool references, EquipmentQuery query)
{
    public string BasePath { get; } = basePath;
    public bool References { get; } = references;
    public string Path => References ? BasePath + "/references" : BasePath;
    public EquipmentQuery Query { get; } = query;
    public bool CanEdit { get; set; }
    public bool CanReadReferences { get; set; }
    public IReadOnlyList<EquipmentRow> Rows { get; set; } = [];
    public IReadOnlyList<EquipmentSiteOption> Sites { get; set; } = [];
    public IReadOnlyList<EquipmentPersonOption> People { get; set; } = [];
    public int Total { get; set; }
    public int Pages => Math.Max(1, (int)Math.Ceiling((double)Total / Query.Size));
    public EquipmentInput? Input { get; set; }
    public string? Feedback { get; set; }

    public string Url(string? panel = null, int? page = null) =>
        QueryHelpers.AddQueryString(Path, Add(Query.Values(page), "panel", panel));
    public string Detail(long id) =>
        QueryHelpers.AddQueryString($"{BasePath}/{id}", "back", Url());
    public string CreateUrl() => QueryHelpers.AddQueryString(Path + "/create", Query.Values());

    private static Dictionary<string, string?> Add(Dictionary<string, string?> values, string key, string? value)
    {
        values[key] = value;
        return values;
    }
}

public sealed class EquipmentDetailPage(string basePath, string back, Equipment machine, EquipmentDetailQuery query)
{
    public string BasePath { get; } = basePath;
    public string Back { get; } = back;
    public Equipment Machine { get; } = machine;
    public EquipmentDetailQuery Query { get; } = query;
    public string Path => $"{BasePath}/{Machine.Id}";
    public string Tab => Query.Tab ?? "repairs";
    public string? Panel { get; set; }
    public string? Feedback { get; set; }
    public bool CanEdit { get; set; }
    public bool CanChangeMode { get; set; }
    public bool CanCreateRepair { get; set; }
    public bool CanPlanMaintenance { get; set; }
    public EquipmentMaintenanceRow? NearestMaintenance { get; set; }
    public IReadOnlyList<string> NearestChecklist { get; set; } = [];
    public IReadOnlyList<EquipmentMaintenanceRow> MaintenanceHistory { get; set; } = [];
    public string? SiteName { get; set; }
    public string? CustodianName { get; set; }
    public EquipmentBadge Badge { get; set; }
    public bool HasRepair { get; set; }
    public bool HasMaintenance { get; set; }
    public int OpenRepairs { get; set; }
    public int Total { get; set; }
    public int Pages => Math.Max(1, (int)Math.Ceiling(Total / 10d));
    public IReadOnlyList<EquipmentRepairRow> Repairs { get; set; } = [];
    public IReadOnlyList<EquipmentSourceRow> Sources { get; set; } = [];
    public IReadOnlyList<EquipmentHistoryRow> History { get; set; } = [];
    public IReadOnlyList<EquipmentDocumentRow> Documents { get; set; } = [];
    public EquipmentDocumentRow? Passport { get; set; }
    public EquipmentDocumentRow? Photo { get; set; }
    public IReadOnlyList<EquipmentSiteOption> Sites { get; set; } = [];
    public IReadOnlyList<EquipmentPersonOption> People { get; set; } = [];
    public EquipmentInput? Input { get; set; }
    public EquipmentDocumentUploadInput? UploadInput { get; set; }
    public EquipmentDocumentHideInput? HideInput { get; set; }
    public Guid? HideAttachmentId { get; set; }

    public string Url(string? tab = null, string? panel = null, int? page = null) =>
        QueryHelpers.AddQueryString(Path, Values(tab, panel, page));

    public string Post(string action) => QueryHelpers.AddQueryString($"{Path}/{action}", Values(null, null, null));

    private Dictionary<string, string?> Values(string? tab, string? panel, int? page) => new()
    {
        ["back"] = Back,
        ["tab"] = (tab ?? Tab) != "repairs" ? tab ?? Tab : null,
        ["panel"] = panel,
        ["page"] = (page ?? (tab is null ? Query.Page : 1)) > 1 ? (page ?? Query.Page).ToString(CultureInfo.InvariantCulture) : null,
        ["from"] = Query.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["to"] = Query.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["repairStatus"] = Query.RepairStatus?.ToString(),
        ["maintenanceStatus"] = Query.MaintenanceStatus?.ToString(),
        ["maintenanceBack"] = Query.MaintenanceBack,
        ["older"] = Query.Older ? "true" : null
    };
}

public static class EquipmentNavigation
{
    public static string Back(string basePath, string? value, bool referencesAllowed)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Contains('#') || value.Any(char.IsControl))
            return basePath;
        var path = value.Split('?', 2)[0];
        return path == basePath || referencesAllowed && path == basePath + "/references" ? value : basePath;
    }
}

public static class EquipmentText
{
    public static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    public const string Unknown = "Нет подтверждённых данных";
    public static string Date(DateOnly? date) => date?.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? "—";
    public static string Moment(DateTime? date) => date is { } time
        ? TimeZoneInfo.ConvertTimeFromUtc(time, Moscow).ToString("dd.MM.yyyy, HH:mm", CultureInfo.InvariantCulture) : "—";
    public static string Size(long bytes) => bytes < 10486 ? "< 0,01 МиБ" :
        (bytes / 1048576d).ToString("0.##", CultureInfo.GetCultureInfo("ru-RU")) + " МиБ";
    public static string Badge(EquipmentBadge badge) => badge switch
    {
        EquipmentBadge.Archived => "В архиве", EquipmentBadge.Stopped => "Остановлено",
        EquipmentBadge.Maintenance => "Обслуживание", EquipmentBadge.Repair => "На ремонте",
        EquipmentBadge.Limited => "Работа с ограничениями", EquipmentBadge.Reference => "Требует актуального подтверждения",
        _ => "Работает"
    };
    public static string Condition(EquipmentCondition? value) => value switch
    {
        EquipmentCondition.Operational => "Работает", EquipmentCondition.Limited => "Работа с ограничениями",
        EquipmentCondition.Stopped => "Остановлено", _ => Unknown
    };
    public static string SourceKind(EquipmentSourceKind kind) => kind switch
    {
        EquipmentSourceKind.FactoryRegister => "Реестр предприятия", EquipmentSourceKind.Passport => "Паспорт",
        EquipmentSourceKind.Act => "Акт", EquipmentSourceKind.StaffAttestation => "Подтверждение сотрудника",
        EquipmentSourceKind.OfficialDocument => "Официальный документ", _ => "Закупка"
    };
    public static string Evidence(EquipmentEvidence evidence) => evidence switch
    {
        EquipmentEvidence.CurrentInstance => "Актуальный экземпляр", EquipmentEvidence.ProcurementNeed => "Потребность в закупке",
        _ => "Историческое упоминание"
    };
    public static string Repair(RepairStatus status) => status switch
    {
        RepairStatus.New => "Новая", RepairStatus.InProgress => "В работе", RepairStatus.Waiting => "Ожидание",
        RepairStatus.Completed => "Выполнена", RepairStatus.Closed => "Закрыта", _ => "Отменена"
    };
    public static string Maintenance(MaintenanceStatus status) => status switch
    {
        MaintenanceStatus.Scheduled => "Запланировано", MaintenanceStatus.InProgress => "Выполняется",
        MaintenanceStatus.Completed => "Завершено", MaintenanceStatus.Cancelled => "Отменено", _ => "Неизвестно"
    };
    public static string Document(EquipmentDocumentKind? kind) => kind switch
    {
        EquipmentDocumentKind.Passport => "Паспорт", EquipmentDocumentKind.Instruction => "Инструкция",
        EquipmentDocumentKind.Act => "Акт", EquipmentDocumentKind.Photo => "Фотография", EquipmentDocumentKind.Other => "Прочее",
        _ => "Файл источника"
    };
    public static IReadOnlyDictionary<string, string> Facts { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["name"] = "Наименование", ["inventory_number"] = "Инвентарный номер", ["site_id"] = "Участок",
        ["condition"] = "Работоспособность", ["model"] = "Модель", ["serial_number"] = "Серийный номер",
        ["location"] = "Местоположение", ["custodian_id"] = "Ответственный", ["commissioned_on"] = "Ввод в эксплуатацию",
        ["instance"] = "Подтверждён конкретный экземпляр", ["photo_allowed"] = "Разрешено использовать фотографию"
    };
}
