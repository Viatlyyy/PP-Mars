using Mars.Library;
using Mars.Library.Model;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Auth;

public sealed class AdminQueries(MarsDbContext db)
{
    public async Task<AdminPage> ListAsync(string kind, string path, AdminQuery query, CancellationToken cancellation)
    {
        query.Normalize();
        var page = new AdminPage(kind, path, query);
        var search = Pattern(query.Q);

        if (page.IsUsers)
        {
            page.SiteOptions = await db.Sites.AsNoTracking().OrderBy(row => row.Name).ThenBy(row => row.Id)
                .Select(row => new AdminSiteOption(row.Id, row.Name, row.IsActive)).ToListAsync(cancellation);
            var users = db.Users.AsNoTracking()
                .Select(user => new
                {
                    User = user,
                    Role = (from membership in db.UserRoles
                            join role in db.Roles on membership.RoleId equals role.Id
                            where membership.UserId == user.Id
                            select role.Name).FirstOrDefault()
                });
            if (query.Q.Length > 0)
                users = users.Where(row => EF.Functions.ILike(row.User.FullName, search, "\\") ||
                    EF.Functions.ILike(row.User.UserName!, search, "\\"));
            if (query.Active is { } userActive)
                users = users.Where(row => row.User.IsActive == userActive);
            if (query.Roles.Length > 0)
                users = users.Where(row => query.Roles.Contains(row.Role!));
            if (query.Sites.Length > 0)
            {
                var matches = db.Sites.Where(site => site.IsActive && query.Sites.Contains(site.Id));
                users = users.Where(row => row.Role == WorkRoles.Administrator && matches.Any() ||
                    db.UserSites.Any(link => link.UserId == row.User.Id && matches.Any(site => site.Id == link.SiteId)));
            }
            page.Total = await users.CountAsync(cancellation);
            query.Page = Math.Min(query.Page, page.Pages);
            page.Users = await users.OrderBy(row => row.User.FullName).ThenBy(row => row.User.Id)
                .Skip(Offset(query)).Take(query.Size)
                .Select(row => new UserAdminRow(row.User.Id, row.User.FullName, row.User.UserName!, row.Role ?? "",
                    (from membership in db.UserSites
                     join site in db.Sites on membership.SiteId equals site.Id
                     where membership.UserId == row.User.Id && site.IsActive
                     orderby site.Name, site.Id
                     select site.Name).ToArray(),
                    row.User.IsActive, row.User.LastSuccessfulLoginAt))
                .ToListAsync(cancellation);
            return page;
        }

        var catalog = Catalog(kind);
        if (query.Q.Length > 0)
            catalog = catalog.Where(row => EF.Functions.ILike(row.Code, search, "\\") ||
                EF.Functions.ILike(row.Name, search, "\\"));
        if (query.Active is { } entryActive)
            catalog = catalog.Where(row => row.IsActive == entryActive);
        page.Total = await catalog.CountAsync(cancellation);
        query.Page = Math.Min(query.Page, page.Pages);
        page.Entries = await catalog.OrderBy(row => row.Code).ThenBy(row => row.Id)
            .Skip(Offset(query)).Take(query.Size).ToListAsync(cancellation);
        return page;
    }

    public Task<UserEditInput?> ReadUserAsync(long id, CancellationToken cancellation) =>
        db.Users.AsNoTracking().Where(user => user.Id == id).Select(user => new UserEditInput
        {
            FullName = user.FullName,
            Login = user.UserName,
            Role = (from membership in db.UserRoles
                    join role in db.Roles on membership.RoleId equals role.Id
                    where membership.UserId == user.Id
                    select role.Name).FirstOrDefault(),
            SiteIds = (from membership in db.UserSites
                       join site in db.Sites on membership.SiteId equals site.Id
                       where membership.UserId == user.Id && site.IsActive
                       orderby site.Id
                       select site.Id).ToArray(),
            IsActive = user.IsActive,
            Version = user.Version
        }).SingleOrDefaultAsync(cancellation);

    public Task<CatalogEditInput?> ReadEntryAsync(string kind, long id, CancellationToken cancellation) =>
        CatalogSnapshot(kind, id).Select(row => new CatalogEditInput
        {
            Code = row.Code, Name = row.Name, IsActive = row.IsActive, Version = row.Version
        }).SingleOrDefaultAsync(cancellation);

    internal IQueryable<CatalogAdminRow> Catalog(string kind) => kind == "sites"
        ? db.Sites.AsNoTracking().Select(row => new CatalogAdminRow
            { Id = row.Id, Code = row.Code, Name = row.Name, IsActive = row.IsActive })
        : db.FaultCategories.AsNoTracking()
            .Select(row => new CatalogAdminRow
            {
                Id = row.Id, Code = row.Code, Name = row.Name, IsActive = row.IsActive,
                IsSystem = row.Code == FaultCategory.OtherCode
            });

    internal IQueryable<CatalogSnapshot> CatalogSnapshot(string kind, long id) => kind == "sites"
        ? db.Database.SqlQuery<CatalogSnapshot>($"SELECT id, code, name, is_active, xmin::text::bigint AS version FROM mars.sites WHERE id = {id}")
        : db.Database.SqlQuery<CatalogSnapshot>($"SELECT id, code, name, is_active, xmin::text::bigint AS version FROM mars.fault_categories WHERE id = {id}");

    private static int Offset(AdminQuery query) => (query.Page - 1) * query.Size;

    private static string Pattern(string value) => "%" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
}

internal sealed class CatalogSnapshot
{
    [System.ComponentModel.DataAnnotations.Schema.Column("id")]
    public long Id { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.Column("code")]
    public string Code { get; set; } = string.Empty;
    [System.ComponentModel.DataAnnotations.Schema.Column("name")]
    public string Name { get; set; } = string.Empty;
    [System.ComponentModel.DataAnnotations.Schema.Column("is_active")]
    public bool IsActive { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.Column("version")]
    public long Version { get; set; }
}
