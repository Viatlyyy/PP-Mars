using System.Globalization;
using Mars.Application.EquipmentRegistry;

namespace Mars.Application.ViewModels;

public sealed record FilterPickerInput(string Search, int Page)
{
    public const int PageSize = 25;

    public static FilterPickerInput Parse(IQueryCollection fields)
    {
        var search = fields["optionSearch"];
        var page = fields["optionPage"];
        var term = search.FirstOrDefault()?.Trim() ?? "";
        if (search.Count > 1 || term.EnumerateRunes().Count() > 100 || term.Any(char.IsControl))
            throw new EquipmentProblem("Введите до 100 символов для поиска.", "optionSearch");
        if (page.Count > 1) throw InvalidPage();
        if (page.Count == 0) return new(term, 1);
        if (!int.TryParse(page[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number is < 1 or > int.MaxValue / PageSize) throw InvalidPage();
        return new(term, number);
    }

    public string LikePattern() => "%" + Search.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";

    private static EquipmentProblem InvalidPage() => new("Укажите допустимую страницу поиска.", "optionPage");
}

public sealed record FilterPickerChoice(string Name, string Url, bool Selected);

public sealed record FilterPicker(
    string Title,
    string Placeholder,
    string ActionUrl,
    string BackUrl,
    IReadOnlyList<KeyValuePair<string, string?>> Fields,
    FilterPickerInput Input,
    IReadOnlyList<FilterPickerChoice> Choices,
    bool HasNext);
