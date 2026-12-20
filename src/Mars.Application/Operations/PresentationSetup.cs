#if DEBUG
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mars.Application.Files;
using Mars.Library.Model;
using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace Mars.Application.Operations;

internal static class PresentationSetup
{
    private const string Database = "mars_presentation";
    private const string Login = "mars_presentation_web";
    private const string ScriptHash = "C60CAF112856E3FDE98519985A9DDA3CD3A8B2306A9DCE078AFA6F29444E1F22";

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var port = 5432;
            if (args.Length > 2 || args.Length == 2 && (!int.TryParse(args[1], out port) || port is < 1 or > 65535))
                throw new InvalidOperationException("После prepare-demo можно указать только номер порта.");
            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            if (!OperatingSystem.IsWindows() || !builder.Environment.IsDevelopment() ||
                !builder.Configuration.GetValue<bool>("Application:TrainingEnvironment"))
                throw new InvalidOperationException("Используйте профиль Mars.Application в Windows в режиме разработки.");

            var profile = Environment.GetEnvironmentVariable("APPDATA");
            var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(profile) || string.IsNullOrEmpty(local) ||
                !Path.IsPathFullyQualified(profile) || !Path.IsPathFullyQualified(local))
                throw new InvalidOperationException("Не найден локальный профиль Windows.");
            var settings = Path.Combine(profile, "Microsoft", "UserSecrets", "Mars.Presentation.Development", "secrets.json");
            if (File.Exists(settings) || !string.IsNullOrEmpty(builder.Configuration.GetConnectionString("Mars")))
                throw new InvalidOperationException("Подключение уже настроено. Существующие параметры сохранены.");

            var folder = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", "database"));
            var sql = (await File.ReadAllTextAsync(Path.Combine(folder, "presentation.sql"))).ReplaceLineEndings("\n");
            if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql))) != ScriptHash)
                throw new InvalidOperationException("Файл presentation.sql отличается от проверенного образца.");
            var pdf = await File.ReadAllBytesAsync(Path.Combine(folder, "placement.pdf"));
            if (Convert.ToHexString(SHA256.HashData(pdf)) != "52721737F40FECBBD950F3C7DF1965DAF21F15FACF576A6751EC8DEE0ED7D7D8")
                throw new InvalidOperationException("Файл placement.pdf повреждён.");

            Console.WriteLine($"Создание новой базы {Database} на 127.0.0.1, порт {port}.");
            Console.WriteLine("Сотрудники, размещение и история работ в примере вымышлены. Используйте отдельные пароли.");
            var admin = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1", Port = port, Database = "postgres", Username = "postgres",
                Password = ReadSecret("Пароль локального postgres"), Pooling = false, Timeout = 8
            };
            await using var server = new NpgsqlConnection(admin.ConnectionString);
            await server.OpenAsync();
            if (server.PostgreSqlVersion.Major is not (17 or 18))
                throw new InvalidOperationException("Требуется PostgreSQL 17 или 18.");
            await using var exists = new NpgsqlCommand("""
                SELECT EXISTS (SELECT FROM pg_database WHERE datname = 'mars_presentation')
                    OR EXISTS (SELECT FROM pg_roles WHERE rolname = 'mars_presentation_web')
                """, server);
            if ((bool)(await exists.ExecuteScalarAsync())!)
                throw new InvalidOperationException("База или роль уже существует. Перезапись запрещена.");

            var first = ReadSecret("Новый пароль администратора сайта, 12–128 символов");
            var others = ReadSecret("Другой пароль для семи демонстрационных сотрудников, 12–128 символов");
            if (first.Length is < 12 or > 128 || others.Length is < 12 or > 128 ||
                first == others || first == admin.Password || others == admin.Password)
                throw new InvalidOperationException("Проверьте длину паролей. Все три пароля должны различаться.");

            var home = Path.Combine(local, "Mars", "Presentation-" + Guid.NewGuid().ToString("N"));
            builder.Configuration["PrivateFiles:Root"] = Path.Combine(home, "private-files");
            var paths = new PrivateFilePaths(builder.Configuration, builder.Environment);
            await using var create = new NpgsqlCommand("CREATE DATABASE mars_presentation TEMPLATE template0 ENCODING 'UTF8'", server);
            await create.ExecuteNonQueryAsync();
            admin.Database = Database;
            await using var connection = new NpgsqlConnection(admin.ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await using var role = new NpgsqlCommand($"CREATE ROLE {Login} LOGIN PASSWORD '{password}'", connection, transaction);
            await role.ExecuteNonQueryAsync();
            await using var restore = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = 90 };
            await restore.ExecuteNonQueryAsync();
            await InitializeAccounts(connection, transaction, first, others);
            await CopyDocuments(connection, transaction, paths, pdf);

            var web = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1", Port = port, Database = Database, Username = Login, Password = password
            };
            var config = new Dictionary<string, string>
            {
                ["ConnectionStrings:Mars"] = web.ConnectionString,
                ["PrivateFiles:Root"] = builder.Configuration["PrivateFiles:Root"]!,
                ["Auth:KeyDirectory"] = Path.Combine(home, "keys")
            };
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            await using (var output = new FileStream(settings, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(output, config);
            try
            {
                await transaction.CommitAsync();
            }
            catch
            {
                File.Delete(settings);
                throw;
            }
            Console.WriteLine("Готово. Запустите Mars.Application через F5. Администратор — a.sokolov.");
            Console.WriteLine("Мастер — d.orlov, ответственный — i.lebedev, исполнитель — s.belov, руководитель — i.volkova.");
            return 0;
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine(error.Message);
        }
        catch (PostgresException error)
        {
            Console.Error.WriteLine($"Ошибка PostgreSQL {error.SqlState}. Проверьте права, версию и наличие базы.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NpgsqlException or TimeoutException)
        {
            Console.Error.WriteLine("Проверьте доступность локального PostgreSQL, файлы комплекта и права на папку профиля.");
        }
        return 1;
    }

    private static async Task InitializeAccounts(NpgsqlConnection connection, NpgsqlTransaction transaction, string first, string others)
    {
        var hasher = new PasswordHasher<Employee>();
        var users = new List<Employee>();
        await using var select = new NpgsqlCommand("SELECT id, user_name, full_name FROM mars.users", connection, transaction);
        await using (var rows = await select.ExecuteReaderAsync())
            while (await rows.ReadAsync())
                users.Add(new Employee { Id = rows.GetInt64(0), UserName = rows.GetString(1), FullName = rows.GetString(2) });
        if (users.Count != 8 || users.Count(u => u.UserName == "a.sokolov") != 1)
            throw new InvalidOperationException("Состав пользователей не совпадает с ведомостью.");
        foreach (var user in users)
        {
            await using var update = new NpgsqlCommand("UPDATE mars.users SET password_hash = $1 WHERE id = $2", connection, transaction);
            update.Parameters.AddWithValue(hasher.HashPassword(user, user.UserName == "a.sokolov" ? first : others));
            update.Parameters.AddWithValue(user.Id);
            await update.ExecuteNonQueryAsync();
        }
    }

    private static async Task CopyDocuments(NpgsqlConnection connection, NpgsqlTransaction transaction, PrivateFilePaths paths, byte[] pdf)
    {
        await using var fetch = new NpgsqlCommand("SELECT id, sha256 FROM mars.attachments WHERE state = 'Ready'", connection, transaction);
        await using var rows = await fetch.ExecuteReaderAsync();
        var digest = SHA256.HashData(pdf);
        var count = 0;
        while (await rows.ReadAsync())
        {
            if (!digest.SequenceEqual(rows.GetFieldValue<byte[]>(1)))
                throw new InvalidOperationException("Контрольная сумма ведомости не совпадает.");
            var folder = paths.Object(rows.GetGuid(0));
            PrivateFilePaths.EnsureDirectory(folder, create: true);
            await using var file = new FileStream(PrivateFilePaths.Original(folder), FileMode.CreateNew, FileAccess.Write);
            await file.WriteAsync(pdf);
            count++;
        }
        if (count != 2)
            throw new InvalidOperationException("Не найдены оба вложения.");
    }

    private static string ReadSecret(string prompt)
    {
        Console.Write(prompt + ": ");
        if (Console.IsInputRedirected)
            return Console.ReadLine() ?? throw new InvalidOperationException("Ввод прерван.");
        var result = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return result.ToString();
            }
            if (key.Key == ConsoleKey.Backspace && result.Length > 0) result.Length--;
            else if (!char.IsControl(key.KeyChar)) result.Append(key.KeyChar);
        }
    }
}
#endif
