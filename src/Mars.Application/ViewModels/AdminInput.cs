using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Mars.Library.Model;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Mars.Application.ViewModels;

public static class AdminRoles
{
    public static IReadOnlyDictionary<string, string> Names { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [WorkRoles.Administrator] = "Администратор",
        [WorkRoles.SiteMaster] = "Мастер участка",
        [WorkRoles.RepairCoordinator] = "Ответственный за ремонт",
        [WorkRoles.Technician] = "Исполнитель",
        [WorkRoles.Manager] = "Руководитель"
    };
}

public sealed class AdminQuery
{
    public string Q { get; set; } = string.Empty;
    public string[] Roles { get; set; } = [];
    public long[] Sites { get; set; } = [];
    public bool? Active { get; set; }
    public int Size { get; set; } = 10;
    public int Page { get; set; } = 1;

    public void Normalize()
    {
        Q = Q?.Trim() ?? string.Empty;
        if (Q.Any(char.IsControl))
            Q = string.Concat(Q.Where(character => !char.IsControl(character)));
        if (Q.Length > 100)
            Q = string.Concat(Q.EnumerateRunes().Take(100).Select(character => character.ToString()));
        Roles = Roles.Where(role => role is not null && AdminRoles.Names.ContainsKey(role)).Distinct().ToArray();
        Sites = Sites.Where(id => id > 0).Distinct().ToArray();
        Size = Size is 10 or 25 or 50 ? Size : 10;
        Page = Math.Max(Page, 1);
    }
}

public sealed class UserEditInput
{
    public Guid? CommandId { get; set; }
    public string? FullName { get; set; }
    public string? Login { get; set; }
    public string? Role { get; set; }
    public long[] SiteIds { get; set; } = [];
    public bool IsActive { get; set; }
    public uint? Version { get; set; }
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Password { get; set; }
    public bool Generate { get; set; }
    public bool Confirmed { get; set; }
}

public sealed class CatalogEditInput
{
    public string? Code { get; set; }
    public string? Name { get; set; }
    public bool IsActive { get; set; }
    public long? Version { get; set; }
    public bool Confirmed { get; set; }
}

public sealed record UserAdminRow(long Id, string FullName, string Login, string Role, string[] SiteNames,
    bool IsActive, DateTime? LastLogin);

public sealed class CatalogAdminRow
{
    public long Id { get; init; }
    public required string Code { get; init; }
    public required string Name { get; init; }
    public bool IsActive { get; init; }
    public bool IsSystem { get; init; }
}

public sealed record AdminSiteOption(long Id, string Name, bool IsActive);

public sealed class AdminPage(string kind, string path, AdminQuery query)
{
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    public string Kind { get; } = kind;
    public string Path { get; } = path;
    public AdminQuery Query { get; } = query;
    public bool IsUsers => Kind == "users";
    public string Title => Kind switch
    {
        "sites" => "Участки",
        "fault-categories" => "Категории неисправностей",
        _ => "Пользователи"
    };

    public int Total { get; set; }
    public int Pages => Math.Max(1, (int)Math.Ceiling((double)Total / Query.Size));
    public IReadOnlyList<UserAdminRow> Users { get; set; } = [];
    public IReadOnlyList<CatalogAdminRow> Entries { get; set; } = [];
    public IReadOnlyList<AdminSiteOption> SiteOptions { get; set; } = [];
    public string? Panel { get; set; }
    public long? TargetId { get; set; }
    public UserEditInput? User { get; set; }
    public CatalogEditInput? Entry { get; set; }
    public string? IssuedPassword { get; set; }
    public string? Feedback { get; set; }
    public string? CurrentSummary { get; set; }
    public bool EntryIsSystem { get; set; }
    public bool OriginalIsActive { get; set; }

    public string Url(string? panel = null, long? id = null, int? page = null) =>
        QueryHelpers.AddQueryString(Path, Values(panel, id, page ?? Query.Page));

    public string Post(string command, long? id = null) =>
        QueryHelpers.AddQueryString($"{Path}/{command}", Values(null, id, Query.Page));

    private IEnumerable<KeyValuePair<string, StringValues>> Values(string? panel, long? id, int page)
    {
        if (Query.Q.Length > 0)
            yield return new("q", Query.Q);
        if (IsUsers && Query.Roles.Length > 0)
            yield return new("roles", Query.Roles);
        if (IsUsers && Query.Sites.Length > 0)
            yield return new("sites", Query.Sites.Select(Format).ToArray());
        if (Query.Active is { } active)
            yield return new("active", active ? "true" : "false");
        if (Query.Size != 10)
            yield return new("size", Format(Query.Size));
        if (page > 1)
            yield return new("page", Format(page));
        if (panel is not null)
            yield return new("panel", panel);
        if (id is not null)
            yield return new("id", Format(id.Value));
    }

    public static string RoleName(string? role) => role is not null && AdminRoles.Names.TryGetValue(role, out var name)
        ? name : "Не назначена";

    public static string Initials(string name) => string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(word => StringInfo.GetNextTextElement(word).ToUpperInvariant()));

    public static string LastLogin(DateTime? date) => date is { } utc
        ? TimeZoneInfo.ConvertTimeFromUtc(utc, Moscow).ToString("dd.MM.yyyy, HH:mm", CultureInfo.InvariantCulture)
        : "Не входил";

    private static string Format(long number) => number.ToString(CultureInfo.InvariantCulture);
}
