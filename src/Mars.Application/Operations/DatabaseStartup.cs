using Mars.Library;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.Operations;

internal static class DatabaseStartup
{
    private const string CheckAccess = """
        SELECT id FROM mars.users LIMIT 0;
        SELECT id FROM mars.equipment LIMIT 0;
        SELECT number FROM mars.repair_requests LIMIT 0;
        SELECT planned_start_at FROM mars.maintenance_tasks LIMIT 0;
        SELECT id FROM mars.work_events LIMIT 0;
        SELECT recipient_id FROM mars.notifications LIMIT 0;
        """;

    public static async Task<string?> CheckAsync(IServiceProvider services, bool bootstrap)
    {
        await using var scope = services.CreateAsyncScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<MarsDbContext>();
            if (bootstrap)
                await db.Database.OpenConnectionAsync(timeout.Token);
            else
                await db.Database.ExecuteSqlRawAsync(CheckAccess, timeout.Token);
            return null;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return "Недостаточно прав для работы с базой данных. Проверьте права роли приложения в PostgreSQL.";
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable
            or PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.InvalidSchemaName)
        {
            return "В базе данных отсутствуют необходимые таблицы или поля. Проверьте базу и примените миграции.";
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            return "Не удалось установить соединение с базой данных. Проверьте доступность PostgreSQL, адрес сервера, имя базы и учётные данные.";
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            return "Неверная строка подключения к базе данных. Проверьте формат ConnectionStrings:Mars.";
        }
    }
}
