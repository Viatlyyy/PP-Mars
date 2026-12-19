using System.ComponentModel.DataAnnotations;

namespace Mars.Application.ViewModels;

public sealed class LoginInput
{
    private string? login;

    [Display(Name = "Логин")]
    [Required(ErrorMessage = "Введите логин.")]
    [RegularExpression(@"[A-Za-z0-9._-]{3,64}", ErrorMessage = "Используйте от 3 до 64 латинских букв, цифр, точек, дефисов или подчёркиваний.")]
    public string? Login { get => login; set => login = value?.Trim(); }

    [Display(Name = "Пароль")]
    [Required(AllowEmptyStrings = true)]
    [StringLength(128, MinimumLength = 1, ErrorMessage = "Введите пароль длиной до 128 символов.")]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? Password { get; set; }

    public string? ReturnUrl { get; set; }
}

public sealed class ChangePasswordInput
{
    [Display(Name = "Текущий пароль")]
    [Required(AllowEmptyStrings = true)]
    [StringLength(128, MinimumLength = 1, ErrorMessage = "Введите текущий пароль длиной до 128 символов.")]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? CurrentPassword { get; set; }

    [Display(Name = "Новый пароль")]
    [Required(AllowEmptyStrings = true)]
    [StringLength(128, MinimumLength = 12, ErrorMessage = "Новый пароль должен содержать от 12 до 128 символов.")]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? NewPassword { get; set; }

    [Display(Name = "Подтверждение пароля")]
    [Required(AllowEmptyStrings = true)]
    [StringLength(128, MinimumLength = 1, ErrorMessage = "Подтвердите новый пароль.")]
    [Compare(nameof(NewPassword), ErrorMessage = "Подтверждение не совпадает с новым паролем.")]
    [DisplayFormat(ConvertEmptyStringToNull = false)]
    public string? ConfirmPassword { get; set; }
}

public sealed record AccountOverview(string FullName, string RoleName, bool IsGlobal, IReadOnlyList<string> Sites);
