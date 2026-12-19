using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.Auth;

public sealed record AdminActor(AccountAccess Account, string SessionKey, long Started);

public sealed record AdminIssue(string Field, string Message, string Reason, int Status = 422);

public sealed record AdminChange(long? Id, string? Password = null, AdminIssue? Issue = null);

public sealed partial class AdminCommands(MarsDbContext db, UserManager<Employee> users,
    RoleManager<IdentityRole<long>> roles, AccountAccessReader access, AccountSessions sessions,
    AccountTransactions transactions, RequestCorrelation correlation, TimeProvider time, AdminQueries queries)
{
    private const string CreationReceiptProvider = "Mars.EmployeeCreation";
    private static readonly RepairStatus[] OpenRepairs =
        [RepairStatus.New, RepairStatus.InProgress, RepairStatus.Waiting];
    private static readonly RepairStatus[] OutstandingRepairs =
        [.. OpenRepairs, RepairStatus.Completed];
    private static readonly MaintenanceStatus[] OpenMaintenance =
        [MaintenanceStatus.Scheduled, MaintenanceStatus.InProgress];

    public Task<AdminChange> SaveUserAsync(AdminActor actor, long? id, UserEditInput input, CancellationToken cancellation) =>
        RunAsync(actor, "Employee", id, id is null ? "CreateEmployee" : "EditEmployee", async currentActor =>
        {
            var existing = id is { } employeeId ? await LoadUserAsync(employeeId, input.Version, cancellation) : null;
            string? receipt = null;
            if (id is null)
            {
                if (input.CommandId is not { } command || command == Guid.Empty)
                    throw Rejection("", "Откройте новую форму создания пользователя.", "MissingCommandId");
                receipt = command.ToString("N");
                if (await db.UserTokens.AnyAsync(row => row.UserId == currentActor.Account.Id &&
                    row.LoginProvider == CreationReceiptProvider && row.Name == receipt, cancellation))
                    Reject("", "Этот запрос создания уже выполнен. Проверьте список. Для нового пароля начните сброс.",
                        "CommandAlreadyCommitted", 409);
            }
            var name = Text(input.FullName, 3, 150, nameof(input.FullName));
            var login = input.Login?.Trim() ?? "";
            if (!LoginPattern().IsMatch(login))
                Reject(nameof(input.Login), "Введите логин из 3–64 латинских букв, цифр, точек, дефисов или подчёркиваний.", "InvalidLogin");
            if (input.Role is not { } role || !AdminRoles.Names.ContainsKey(role))
                throw Rejection(nameof(input.Role), "Выберите одну из доступных ролей.", "InvalidRole");
            var chosenSites = input.SiteIds.Distinct().Order().ToArray();
            if (chosenSites.Any(site => site <= 0))
                Reject(nameof(input.SiteIds), "Проверьте выбранные участки.", "InvalidSites");
            if (role != WorkRoles.Administrator && chosenSites.Length == 0)
                Reject(nameof(input.SiteIds), "Выберите хотя бы один активный участок.", "SiteRequired");
            if (chosenSites.Length > 0)
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT id FROM mars.sites WHERE id = ANY({chosenSites}) ORDER BY id FOR SHARE", cancellation);
                if (await db.Sites.CountAsync(row => row.IsActive && chosenSites.Contains(row.Id), cancellation) != chosenSites.Length)
                    Reject(nameof(input.SiteIds), "Один или несколько выбранных участков недоступны.", "InvalidSites");
            }
            if (role == WorkRoles.Administrator)
                chosenSites = [];

            var normalized = users.NormalizeName(login);
            if (await db.Users.AnyAsync(user => user.NormalizedUserName == normalized && user.Id != id, cancellation))
                Reject(nameof(input.Login), "Этот логин уже занят.", "DuplicateLogin");
            if (!await roles.RoleExistsAsync(role))
                Reject(nameof(input.Role), "Выбранная роль недоступна.", "InvalidRole");

            if (existing is null)
            {
                var password = TemporaryPassword(input);
                var employee = new Employee
                {
                    FullName = name, UserName = login, IsActive = input.IsActive,
                    MustChangePassword = true, LockoutEnabled = true
                };
                RequireIdentity(await users.CreateAsync(employee, password), nameof(input.Password));
                RequireIdentity(await users.AddToRoleAsync(employee, role));
                db.UserSites.AddRange(chosenSites.Select(site => new UserSite { UserId = employee.Id, SiteId = site }));
                db.UserTokens.Add(new IdentityUserToken<long>
                {
                    UserId = currentActor.Account.Id, LoginProvider = CreationReceiptProvider, Name = receipt!, Value = "1"
                });
                Audit(currentActor, "Employee", employee.Id, "CreateEmployee", "Succeeded",
                    new { after = new { name, login, role, sites = chosenSites, active = employee.IsActive } });
                return new(employee.Id, password);
            }

            var previousRole = (await users.GetRolesAsync(existing)).SingleOrDefault();
            var previousSites = await db.UserSites.Where(link => link.UserId == existing.Id).OrderBy(link => link.SiteId)
                .Select(link => link.SiteId).ToArrayAsync(cancellation);
            var dormantSites = role == WorkRoles.Administrator || previousRole == WorkRoles.Administrator ? [] :
                await db.Sites.Where(site => !site.IsActive && previousSites.Contains(site.Id))
                    .Select(site => site.Id).ToArrayAsync(cancellation);
            var nextSites = chosenSites.Concat(dormantSites).Order().ToArray();
            if (existing.IsActive && !input.IsActive && !input.Confirmed)
                Reject(nameof(input.Confirmed), "Подтвердите отключение учётной записи.", "ConfirmationRequired");
            if (previousRole == WorkRoles.Administrator && (role != previousRole || existing.IsActive && !input.IsActive)
                && !await (from user in db.Users
                          join membership in db.UserRoles on user.Id equals membership.UserId
                          join assignedRole in db.Roles on membership.RoleId equals assignedRole.Id
                          where user.Id != existing.Id && user.IsActive && assignedRole.Name == WorkRoles.Administrator
                          select user.Id).AnyAsync(cancellation))
                Reject("", "Нельзя отключить или понизить последнего активного администратора.", "LastAdministrator");

            var membershipChanged = previousRole != role || !previousSites.SequenceEqual(nextSites);
            var activeChanged = existing.IsActive != input.IsActive;
            if (membershipChanged || activeChanged)
                await EnsureAssignmentsAsync(existing.Id, input.IsActive, role, chosenSites, cancellation);
            var before = new { name = existing.FullName, login = existing.UserName, role = previousRole,
                sites = previousSites, active = existing.IsActive };
            existing.FullName = name;
            existing.UserName = login;
            existing.IsActive = input.IsActive;
            if (previousRole != role)
            {
                if (previousRole is not null)
                    RequireIdentity(await users.RemoveFromRoleAsync(existing, previousRole));
                RequireIdentity(await users.AddToRoleAsync(existing, role));
            }
            if (!previousSites.SequenceEqual(nextSites))
            {
                var removed = previousSites.Except(nextSites).ToArray();
                await db.UserSites.Where(link => link.UserId == existing.Id && removed.Contains(link.SiteId))
                    .ExecuteDeleteAsync(cancellation);
                db.UserSites.AddRange(nextSites.Except(previousSites)
                    .Select(site => new UserSite { UserId = existing.Id, SiteId = site }));
            }
            if (membershipChanged || activeChanged)
            {
                RequireIdentity(await users.UpdateSecurityStampAsync(existing));
                await sessions.RevokeAsync(existing.Id, null, cancellation);
            }
            else if (before.name != name || before.login != login)
                RequireIdentity(await users.UpdateAsync(existing));

            Audit(currentActor, "Employee", existing.Id, "EditEmployee", "Succeeded", new
            {
                before, after = new { name, login, role, sites = nextSites, active = existing.IsActive }
            });
            return new(existing.Id);
        }, cancellation);

    public Task<AdminChange> ResetPasswordAsync(AdminActor actor, long id, UserEditInput input, CancellationToken cancellation) =>
        RunAsync(actor, "Employee", id, "ResetTemporaryPassword", async currentActor =>
        {
            var employee = await LoadUserAsync(id, input.Version, cancellation);
            if (!input.Confirmed)
                Reject(nameof(input.Confirmed), "Подтвердите сброс пароля и завершение сеансов.", "ConfirmationRequired");
            var password = TemporaryPassword(input);
            var token = await users.GeneratePasswordResetTokenAsync(employee);
            employee.MustChangePassword = true;
            RequireIdentity(await users.ResetPasswordAsync(employee, token, password), nameof(input.Password));
            await sessions.RevokeAsync(id, null, cancellation);
            Audit(currentActor, "Employee", id, "ResetTemporaryPassword", "Succeeded", new { mustChangePassword = true });
            return new(id, password);
        }, cancellation);

    public Task<AdminChange> SaveCatalogAsync(AdminActor actor, string kind, long? id, CatalogEditInput input,
        CancellationToken cancellation)
    {
        var site = kind == "sites";
        var type = site ? "Site" : "FaultCategory";
        var action = id is null ? $"Create{type}" : $"Edit{type}";
        return RunAsync(actor, type, id, action, async currentActor =>
        {
            var name = Text(input.Name, 3, 100, nameof(input.Name));
            var code = input.Code?.Trim().ToUpperInvariant();
            CatalogSnapshot? before = null;
            if (id is { } key)
            {
                if (site)
                    await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.sites WHERE id = {key} FOR UPDATE", cancellation);
                else
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT id FROM mars.fault_categories WHERE id = {key} FOR UPDATE", cancellation);
                before = await queries.CatalogSnapshot(kind, key).SingleOrDefaultAsync(cancellation)
                    ?? throw Rejection("", "Запись справочника не найдена.", "NotFound", 404);
                if (before.Version != input.Version)
                    Reject("", "Запись уже изменилась. Откройте актуальную форму перед повтором.", "StaleVersion", 409);
                if (!site)
                {
                    if (!string.IsNullOrEmpty(code) && !string.Equals(code, before.Code, StringComparison.OrdinalIgnoreCase))
                        Reject(nameof(input.Code), "Код существующей категории изменить нельзя.", "FixedCode");
                    code = before.Code;
                }
                if (before.IsActive && !input.IsActive && !input.Confirmed)
                    Reject(nameof(input.Confirmed), "Подтвердите деактивацию записи справочника.", "ConfirmationRequired");
            }
            code = Text(code, 2, site ? 20 : 30, nameof(input.Code));
            if (!site && name.Equals("Не определена", StringComparison.OrdinalIgnoreCase))
                Reject(nameof(input.Name), "«Не определена» означает отсутствие категории в заявке.", "ReservedUndefined");
            if (!site && code != FaultCategory.OtherCode && name.Equals("Другое", StringComparison.OrdinalIgnoreCase))
                Reject(nameof(input.Name), "Название «Другое» зарезервировано для системного кода OTHER.", "ReservedOther");
            if (!site && code == FaultCategory.OtherCode && (!input.IsActive ||
                name != (before?.Name ?? "Другое")))
                Reject("", "Системная категория OTHER создаётся с названием «Другое» и остаётся активной.", "ProtectedOther");
            if ((before is null || before.Code != code) &&
                await queries.Catalog(kind).AnyAsync(row => row.Id != id && row.Code.ToUpper() == code, cancellation))
                Reject(nameof(input.Code), "Запись с таким кодом уже существует.", "DuplicateCode");

            long target;
            if (site)
            {
                var row = id is null ? new Site { Name = name, Code = code } :
                    await db.Sites.SingleAsync(row => row.Id == id, cancellation);
                if (before is not null && before.IsActive != input.IsActive)
                    await ChangeSiteScopeAsync(currentActor, row.Id, input.IsActive, cancellation);
                row.Code = code;
                row.Name = name;
                row.IsActive = input.IsActive;
                if (id is null)
                    db.Sites.Add(row);
                await db.SaveChangesAsync(cancellation);
                target = row.Id;
            }
            else
            {
                var row = id is null ? new FaultCategory { Name = name, Code = code } :
                    await db.FaultCategories.SingleAsync(row => row.Id == id, cancellation);
                if (before is { IsActive: true } && !input.IsActive)
                    await EnsureCategoryCanDeactivateAsync(row.Id, cancellation);
                row.Name = name;
                row.IsActive = input.IsActive;
                if (id is null)
                    db.FaultCategories.Add(row);
                await db.SaveChangesAsync(cancellation);
                target = row.Id;
            }
            Audit(currentActor, type, target, action, "Succeeded", new
            {
                before = before is null ? null : new { code = before.Code, name = before.Name, active = before.IsActive },
                after = new { code, name, active = input.IsActive }
            });
            return new(target);
        }, cancellation);
    }

    public Task AuditInvalidAsync(AdminActor actor, string type, long? id, string action, CancellationToken cancellation) =>
        RecordDenialAsync(actor, type, id, action, "InvalidForm", cancellation);

    private async Task<AdminChange> RunAsync(AdminActor actor, string type, long? id, string action,
        Func<AdminActor, Task<AdminChange>> change, CancellationToken cancellation)
    {
        AdminIssue issue;
        try
        {
            return await transactions.RunAsync(async () =>
            {
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(9969, 5)", cancellation);
                var ids = id is { } target && type == "Employee" && target != actor.Account.Id
                    ? new[] { actor.Account.Id, target } : [actor.Account.Id];
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT id FROM mars.users WHERE id = ANY({ids}) ORDER BY id FOR UPDATE", cancellation);
                var fresh = await access.ReadAsync(actor.Account.Id, cancellation);
                if (fresh is not { IsGlobal: true, MustChangePassword: false } || fresh.Stamp != actor.Account.Stamp ||
                    !await sessions.ValidateAsync(actor.Account.Id, actor.SessionKey, actor.Started,
                        time.GetUtcNow(), false, cancellation))
                    throw Rejection("", "Сеанс администратора завершён. Войдите снова.", "ActorAccessChanged", 401);
                return await change(actor with { Account = fresh });
            }, cancellation);
        }
        catch (AdminRejection error)
        {
            issue = error.Issue;
        }
        catch (DbUpdateConcurrencyException)
        {
            issue = new("", "Данные изменились. Откройте актуальную форму перед повтором.", "StaleVersion", 409);
        }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: { } constraint } &&
            constraint.ToUpperInvariant() is "USERNAMEINDEX" or "IX_SITES_CODE" or "IX_FAULT_CATEGORIES_CODE")
        {
            issue = type == "Employee"
                ? new(nameof(UserEditInput.Login), "Этот логин уже занят.", "DuplicateLogin")
                : new(nameof(CatalogEditInput.Code), "Запись с таким кодом уже существует.", "DuplicateCode");
        }
        await RecordDenialAsync(actor, type, id, action, issue.Reason, cancellation);
        return new(id, Issue: issue);
    }

    private Task<bool> RecordDenialAsync(AdminActor actor, string type, long? id, string action, string reason,
        CancellationToken cancellation) =>
        transactions.RunAsync(() =>
        {
            Audit(actor, type, id, action, "Denied", new { reason });
            return Task.FromResult(true);
        }, cancellation);

    private async Task<Employee> LoadUserAsync(long id, uint? version, CancellationToken cancellation)
    {
        var employee = await db.Users.SingleOrDefaultAsync(user => user.Id == id, cancellation)
            ?? throw Rejection("", "Учётная запись не найдена.", "NotFound", 404);
        if (employee.Version != version)
            Reject("", "Учётная запись уже изменилась. Откройте актуальную форму перед повтором.", "StaleVersion", 409);
        return employee;
    }

    private async Task EnsureAssignmentsAsync(long id, bool active, string role, long[] sites, CancellationToken cancellation)
    {
        var canBeAssigned = active && role is WorkRoles.Technician or WorkRoles.RepairCoordinator;
        var repairs = await (from row in db.RepairRequests
                            join site in db.Sites on row.SiteId equals site.Id
                            where row.AssigneeId == id && OpenRepairs.Contains(row.Status) &&
                                (!canBeAssigned || !sites.Contains(row.SiteId))
                            orderby row.Id
                            select new { row.Number, row.Subject, row.Status, Site = site.Name }).Take(11).ToListAsync(cancellation);
        var tasks = await (from row in db.MaintenanceTasks
                          join site in db.Sites on row.SiteId equals site.Id
                          where row.AssigneeId == id && row.VoidedAt == null && OpenMaintenance.Contains(row.Status) &&
                              (!canBeAssigned || !sites.Contains(row.SiteId))
                          orderby row.Id
                          select new { row.Id, row.Title, row.Status, Site = site.Name }).Take(11).ToListAsync(cancellation);
        Block("Сначала переназначьте незавершённые работы", "ActiveAssignments",
            repairs.Select(row => $"заявка {row.Number} «{row.Subject}» ({RepairName(row.Status)}, {row.Site})")
                .Concat(tasks.Select(row => $"ТО №{row.Id} «{row.Title}» ({MaintenanceName(row.Status)}, {row.Site})")));
    }

    private async Task ChangeSiteScopeAsync(AdminActor actor, long siteId, bool active, CancellationToken cancellation)
    {
        var members = from link in db.UserSites
                      join membership in db.UserRoles on link.UserId equals membership.UserId
                      join role in db.Roles on membership.RoleId equals role.Id
                      where link.SiteId == siteId && role.Name != WorkRoles.Administrator
                      select link.UserId;
        var ids = await members.Distinct().ToArrayAsync(cancellation);
        if (ids.Length > 0)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM mars.users WHERE id = ANY({ids}) ORDER BY id FOR UPDATE", cancellation);
        if (!active)
        {
            var equipment = await db.Equipment.Where(row => row.SiteId == siteId && !row.IsArchived)
                .OrderBy(row => row.Id).Select(row => new { row.Id, row.Name }).Take(11).ToListAsync(cancellation);
            var repairs = await db.RepairRequests.Where(row => row.SiteId == siteId && OutstandingRepairs.Contains(row.Status))
                .OrderBy(row => row.Id).Select(row => new { row.Number, row.Subject, row.Status }).Take(11).ToListAsync(cancellation);
            var tasks = await db.MaintenanceTasks.Where(row => row.SiteId == siteId && row.VoidedAt == null &&
                    OpenMaintenance.Contains(row.Status))
                .OrderBy(row => row.Id).Select(row => new { row.Id, row.Title, row.Status }).Take(11).ToListAsync(cancellation);
            Block("На участке остаются оборудование или открытые работы", "SiteInUse",
                equipment.Select(row => $"оборудование №{row.Id} «{row.Name}»")
                    .Concat(repairs.Select(row => $"заявка {row.Number} «{row.Subject}» ({RepairName(row.Status)})"))
                    .Concat(tasks.Select(row => $"ТО №{row.Id} «{row.Title}» ({MaintenanceName(row.Status)})")));
            var stranded = await db.Users.Where(user => ids.Contains(user.Id) &&
                    !(from other in db.UserSites
                      join site in db.Sites on other.SiteId equals site.Id
                      where other.UserId == user.Id && site.Id != siteId && site.IsActive
                      select site.Id).Any())
                .OrderBy(user => user.FullName).ThenBy(user => user.Id)
                .Select(user => new { user.FullName, user.UserName }).Take(11).ToListAsync(cancellation);
            Block("Сначала назначьте другой активный участок сотрудникам", "LastAccessibleSite",
                stranded.Select(row => $"{row.FullName} ({row.UserName})"));
        }
        if (ids.Length == 0)
            return;

        var stamp = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        await db.Users.Where(user => ids.Contains(user.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.SecurityStamp, stamp), cancellation);
        await sessions.RevokeAsync(ids, cancellation);
        Audit(actor, "Site", siteId, "UpdateScopeSessions", "Succeeded", new { affectedCount = ids.Length });
    }

    private async Task EnsureCategoryCanDeactivateAsync(long id, CancellationToken cancellation)
    {
        var unresolved = await db.RepairRequests.Where(row => row.FaultCategoryId == id &&
                row.CategoryConfirmedById == null && OutstandingRepairs.Contains(row.Status))
            .OrderBy(row => row.Id).Select(row => new { row.Number, row.Subject, row.Status }).Take(11).ToListAsync(cancellation);
        Block("Сначала подтвердите или измените категорию в открытых заявках", "CategoryPendingConfirmation",
            unresolved.Select(row => $"заявка {row.Number} «{row.Subject}» ({RepairName(row.Status)})"));
    }

    private void Audit(AdminActor actor, string type, long? id, string action, string outcome, object details) =>
        transactions.Audit(action, outcome, correlation.Id, actor.Account.Id, actor.Account.FullName, type, id,
            JsonSerializer.SerializeToElement(details));

    private static string TemporaryPassword(UserEditInput input)
    {
        if (input.Generate && string.IsNullOrEmpty(input.Password))
            return Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        if (input.Generate || input.Password is not { Length: >= 12 and <= 128 } ||
            input.Password.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0)
            throw Rejection(nameof(input.Password), "Введите пароль из 12–128 символов без перевода строки или выберите генерацию.",
                "InvalidPassword");
        return input.Password;
    }

    private static string Text(string? value, int min, int max, string field)
    {
        var text = value?.Trim() ?? "";
        var length = text.EnumerateRunes().Count();
        if (length < min || length > max || text.Any(char.IsControl))
            Reject(field, $"Введите от {min} до {max} символов без управляющих знаков.", "InvalidText");
        return text;
    }

    private static void RequireIdentity(IdentityResult result, string field = "")
    {
        if (result.Succeeded)
            return;
        if (result.Errors.Any(row => row.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure)))
            Reject("", "Учётная запись уже изменилась. Откройте актуальную форму перед повтором.", "StaleVersion", 409);
        if (result.Errors.Any(row => row.Code == nameof(IdentityErrorDescriber.DuplicateUserName)))
            Reject(nameof(UserEditInput.Login), "Этот логин уже занят.", "DuplicateLogin");
        if (result.Errors.Any(row => row.Code.StartsWith("Password", StringComparison.Ordinal)))
            Reject(nameof(UserEditInput.Password), "Пароль не соответствует требованиям.", "InvalidPassword");
        Reject(field, "Не удалось сохранить учётную запись. Проверьте поля и повторите действие.", "IdentityRejected");
    }

    private static void Block(string message, string reason, IEnumerable<string> items)
    {
        var visible = items.Take(11).ToArray();
        if (visible.Length > 0)
            Reject("", $"{message}: {string.Join("; ", visible.Take(10))}{(visible.Length > 10 ? "; и другие" : ".")}", reason);
    }

    private static string RepairName(RepairStatus status) => status switch
    {
        RepairStatus.New => "Новая",
        RepairStatus.InProgress => "В работе",
        RepairStatus.Waiting => "Ожидание",
        RepairStatus.Completed => "Выполнена",
        _ => status.ToString()
    };

    private static string MaintenanceName(MaintenanceStatus status) =>
        status == MaintenanceStatus.Scheduled ? "Запланировано" : "Выполняется";

    private static void Reject(string field, string message, string reason, int status = 422) =>
        throw Rejection(field, message, reason, status);

    private static AdminRejection Rejection(string field, string message, string reason, int status = 422) =>
        new(new(field, message, reason, status));

    private sealed class AdminRejection(AdminIssue issue) : Exception
    {
        public AdminIssue Issue { get; } = issue;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{3,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LoginPattern();
}
