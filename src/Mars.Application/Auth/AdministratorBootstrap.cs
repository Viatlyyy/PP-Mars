using System.Text;
using System.Text.RegularExpressions;
using Mars.Library;
using Mars.Library.Model;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Auth;

public enum BootstrapResult { Created, AlreadyInstalled, LoginTaken, RecoveryRequired, InvalidInput }

public sealed partial class AdministratorBootstrap(MarsDbContext db, UserManager<Employee> users,
    AccountTransactions transactions, RequestCorrelation correlation)
{
    public Task<BootstrapResult> CreateAsync(string login, string fullName, string password, CancellationToken cancellation)
    {
        login = login.Trim();
        fullName = fullName.Trim();
        if (!LoginPattern().IsMatch(login) || fullName.Length is < 3 or > 150 ||
            fullName.Any(char.IsControl) || password.Length is < 12 or > 128)
            return Task.FromResult(BootstrapResult.InvalidInput);

        return transactions.RunAsync(async () =>
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(9969, 5)", cancellation);
            var admins = from membership in db.UserRoles
                         join user in db.Users on membership.UserId equals user.Id
                         where membership.RoleId == 5
                         select user.IsActive;
            if (await admins.AnyAsync(active => active, cancellation))
                return BootstrapResult.AlreadyInstalled;
            if (await admins.AnyAsync(cancellation))
                return BootstrapResult.RecoveryRequired;
            if (await users.FindByNameAsync(login) is not null)
                return BootstrapResult.LoginTaken;

            var admin = new Employee
            {
                UserName = login, FullName = fullName, IsActive = true,
                MustChangePassword = true, LockoutEnabled = true
            };
            var created = await users.CreateAsync(admin, password);
            if (!created.Succeeded)
                throw new InvalidOperationException("Identity rejected administrator creation.");

            var assigned = await users.AddToRoleAsync(admin, WorkRoles.Administrator);
            if (!assigned.Succeeded)
                throw new InvalidOperationException("Identity rejected administrator membership.");

            transactions.Audit("BootstrapAdministrator", "Succeeded", correlation.Id, admin);
            return BootstrapResult.Created;
        }, cancellation);
    }

    public static async Task<int> RunCliAsync(IServiceProvider services, string[] args)
    {
        if (args.Length != 1 || Console.IsInputRedirected)
        {
            Console.Error.WriteLine("Запустите bootstrap-admin в интерактивном терминале без дополнительных аргументов.");
            return 2;
        }

        Console.Write("Логин администратора: ");
        var login = Console.ReadLine();
        Console.Write("Полное имя: ");
        var name = Console.ReadLine();
        if (login is null || name is null)
            return 2;

        var password = ReadPassword("Временный пароль (12–128 символов): ");
        var confirmation = ReadPassword("Повторите временный пароль: ");
        if (password != confirmation)
        {
            Console.Error.WriteLine("Пароли не совпадают.");
            return 2;
        }

        await using var scope = services.CreateAsyncScope();
        try
        {
            var result = await scope.ServiceProvider.GetRequiredService<AdministratorBootstrap>()
                .CreateAsync(login, name, password, CancellationToken.None);
            Console.WriteLine(result switch
            {
                BootstrapResult.Created => "Администратор создан. При первом входе требуется смена пароля.",
                BootstrapResult.AlreadyInstalled => "Активный администратор уже существует.",
                BootstrapResult.LoginTaken => "Логин занят. Выберите другой.",
                BootstrapResult.RecoveryRequired => "Есть отключённая запись администратора. Требуется восстановление доступа.",
                _ => "Проверьте формат логина, имя и длину временного пароля."
            });
            return result is BootstrapResult.Created or BootstrapResult.AlreadyInstalled ? 0 : 2;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Не удалось завершить установку. Проверьте подключение, схему и права роли установки.");
            return 1;
        }
    }

    private static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        var value = new StringBuilder(128);
        var overflow = 0;
        for (var key = Console.ReadKey(intercept: true); key.Key != ConsoleKey.Enter; key = Console.ReadKey(intercept: true))
        {
            if (key.Key == ConsoleKey.Backspace)
            {
                if (overflow > 0)
                    overflow--;
                else if (value.Length > 0)
                    value.Length--;
            }
            else if (!char.IsControl(key.KeyChar))
            {
                if (value.Length < 128)
                    value.Append(key.KeyChar);
                else if (overflow < int.MaxValue)
                    overflow++;
            }
        }
        Console.WriteLine();
        return overflow == 0 ? value.ToString() : string.Empty;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{3,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LoginPattern();
}
